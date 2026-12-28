using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using SI.Bindable;
using SI.Core;
using SI.Input;
using SI.UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace RegenerateFM.FM26
{
    // The Squad menu's Generate faces… (and the All Staff table's, StaffBatch.cs):
    // scanning the list and making the missing faces one at a time. Either
    // confirmation can include the club's other list, players or staff, which is
    // counted first and done after the list the batch starts on.
    public sealed partial class Plugin
    {
        private sealed class SquadScan
        {
            public ListKind Kind;
            // The team page whose players are read (ListTeam), or null.
            public string Team;
            // Still on the way to the list (the other list, for the confirmation's tick box).
            public bool Finding;
            public System.DateTime StartedUtc = System.DateTime.UtcNow;
            public System.DateTime NextStepUtc;
            // Counting the other list for this confirmation.
            public SquadOffer Offer;
            public ScrollView List;
            public float OriginalY;
            public System.DateTime TopReadyUtc;
            public bool AwaitTop = true;
            public float LastY = -1;
            public int Steps;
            public int ExpectedCount;
            public int Passes = 1;
            // How many had been read when this pass began.
            public int ReadBeforePass;
            public readonly Dictionary<string, SquadCandidate> Portraits = new Dictionary<string, SquadCandidate>(StringComparer.Ordinal);
            public readonly HashSet<string> Missing = new HashSet<string>(StringComparer.Ordinal);
            public Label Status;
            // Update aged faces… (AgedFaces) rather than Generate faces…; Quiet
            // when the plugin offered it itself, so finding none says nothing.
            public bool Ageing;
            public bool Quiet;
        }

        private sealed class SquadCandidate
        {
            public ListKind Kind;
            public string Key;
            public string Name;
            public int Age;
            public string Address;
        }

        private enum SquadStage { FindList, FindPlayer, AwaitProfile, Request, Refresh, ReturnToSquad, AwaitSquad }

        // A confirmation's lists: the one scanned, and the club's other list once counted.
        private sealed class SquadOffer
        {
            public ListKind Kind;
            public List<SquadCandidate> Missing;
            public int Count;
            // The team page the scanned players are on (SquadScan.Team).
            public string Team;
            public List<SquadCandidate> OtherMissing;
            public int OtherCount;
            public string OtherProblem;  // why the other list couldn't be counted
            // With RegenerateFM credits, the balance, read once for the
            // confirmation (BalanceChecked); null when there's none to read
            // or it couldn't be read, and the confirmation is as without credits.
            public bool BalanceChecked;
            public Credits.Account Balance;
            // Missing are faces to update (Update aged faces…), not faces to make.
            public bool Ageing;
            // Offered by the plugin itself, once a season (CheckAgedFacesOffer).
            public bool Seasonal;
        }

        private sealed class SquadBatch
        {
            public readonly List<SquadCandidate> Queue = new List<SquadCandidate>();
            public int Index;
            public int Completed;
            public SquadStage Stage = SquadStage.FindPlayer;
            public System.DateTime StageStartedUtc = System.DateTime.UtcNow;
            public ScrollView List;
            public float LastY = -1;
            public int SearchSteps;
            public Task<GenerationResult> Request;
            public ImageSettings Settings;
            public long PersonId;
            public int GraphicsSerial;
            public Label Status;
            public bool StopAfterCurrent;
            public System.DateTime NextPlayerUtc;
            public System.DateTime? UnfocusedSinceUtc;
            // A TeamSquadReport page's team ("Atlanta United Academy"): Squad opens
            // the Overview, so the batch goes on to this team's tab from there.
            // Null when the batch started on Squad > Overview's own table.
            public string ReturnTab;
            // A team page rather than Squad > Overview's own table (a youth tab,
            // another club's team, or the club's women's team from its club page):
            // return to it with FM26's Back button.
            public bool ReturnByBack;
            public bool TabClicked;
            // The team page the players were read on, when the batch comes to them
            // from the staff list: a youth team ("MK Dons U18s") is a tab beside
            // Squad > Overview, not the Club Site's first team. Null for the
            // first team's own table.
            public string Team;
            public System.DateTime? TeamTabClickedUtc;
            public int NeedsScouting;
            // Staff whose names don't open a profile (an owner, for one).
            public readonly List<string> Unopened = new List<string>();
            // Clicks on the current staff member's name so far.
            public int StaffClicked;
            public System.DateTime NextStepUtc;
            // After a face made with RegenerateFM credits: what's left, for the status.
            public Credits.Account CreditsLeft;
            // Update face for each (aged faces), rather than Generate face.
            public bool Update;
            public ListKind Kind => Queue[Index].Kind;
        }

        private void CheckSquadMenu()
        {
            var root = CurrentRoot();
            var table = SquadTable(root);
            if (table == null || FindScroll(table) == null)
            {
                // Off the squad pages this is the normal case, so only say why on a
                // page that has a player table without the rows RegenerateFM reads.
                if (table != null)
                    NoteSquadMenu("the squad table has no scrolling list of NameButtons: " + Ancestry(table));
                else
                    _squadMenuNote = null;
                RemoveSquadMenuButton();
                return;
            }
            // The top Squad navigation dropdown is a floating, virtualized View.
            // "Squad Numbers" uniquely identifies this menu on the checked build.
            // Reading every text on the page is slow, so only the floating layer
            // that FM26's dropdowns open in is read.
            var menuItem = FindText(FindNamed(root, "floating-element-root") ?? root, "Squad Numbers");
            var menuList = menuItem;
            while (menuList != null && menuList.name != "View")
                menuList = menuList.parent;
            // In another language: the dropdown that opens under SquadButton.
            menuList ??= SquadDropdownList(root);
            if (menuList == null || menuList.worldBound.width < 100)
            {
                // A closed dropdown is the usual case; only odd matches are logged.
                if (menuItem != null)
                    NoteSquadMenu(menuList == null ? "\"Squad Numbers\" has no parent named View: " + Ancestry(menuItem)
                    : "the dropdown's View is " + menuList.worldBound.width + " px wide");
                RemoveSquadMenuButton();
                return;
            }
            var scroll = menuList.parent?.TryCast<ScrollView>();
            if (scroll == null)
            {
                NoteSquadMenu("the dropdown's View isn't in a ScrollView: " + Ancestry(menuList));
                return;
            }
            NoteSquadMenu("dropdown found");
            // FM26 closes the dropdown when the pointer leaves it, so the item goes
            // inside the dropdown, after its list: moving to it never leaves the menu.
            var dropdown = scroll.parent;
            if (_squadMenuButton != null && _squadMenuButton.parent != null && _squadMenuList == menuList)
            {
                string label = Text.T("Generate faces…");
                if (_squadMenuButton.text != label)
                    _squadMenuButton.text = label;
                if (_agedMenuButton != null && _agedMenuButton.text != Text.T("Update aged faces…"))
                    _agedMenuButton.text = Text.T("Update aged faces…");
                if (_squadMenuButton.parent == root)
                {
                    PositionSquadMenuButton(_squadMenuButton, scroll, root, 0);
                    if (_agedMenuButton != null)
                        PositionSquadMenuButton(_agedMenuButton, scroll, root, 38);
                }
                return;
            }
            RemoveSquadMenuButton();
            var button = new Button((Il2CppSystem.Action)(System.Action)(() => StartSquadScan(ListKind.Players)))
            {
                name = "regeneratefm-squad-command", text = Text.T("Generate faces…"), focusable = false
            };
            // Update aged faces… below it: faces made two or more years ago (AgedFaces).
            var aged = new Button((Il2CppSystem.Action)(System.Action)(() => StartSquadScan(ListKind.Players, ageing: true)))
            {
                name = "regeneratefm-aged-command", text = Text.T("Update aged faces…"), focusable = false
            };
            foreach (var item in new[] { button, aged })
            {
                item.style.height = 36;
                item.style.flexShrink = 0;
                item.style.color = Color.white;
                item.style.backgroundColor = new Color(0.18f, 0.13f, 0.24f, 1f);
                item.style.unityTextAlign = TextAnchor.MiddleLeft;
                item.style.paddingLeft = 12;
                if (dropdown != null)
                {
                    dropdown.Add(item);
                }
                else
                {
                    item.style.position = Position.Absolute;
                    PositionSquadMenuButton(item, scroll, root, item == aged ? 38 : 0);
                    root.Add(item);
                }
                Directed(item);
            }
            _squadMenuButton = button;
            _agedMenuButton = aged;
            _squadMenuList = menuList;
            var chain = new List<string>();
            for (VisualElement element = scroll; element != null && chain.Count < 6; element = element.parent)
                chain.Add((element.name ?? "") + " " + element.GetType().Name + " " + element.worldBound);
            Log.LogInfo("RegenerateFM squad command added to Squad menu " + (dropdown != null ? "(inside it)" : "(below it)") +
                        "; dropdown: " + string.Join(" < ", chain));
        }

        private static void PositionSquadMenuButton(VisualElement button, ScrollView scroll, VisualElement root, float below)
        {
            button.style.width = scroll.worldBound.width;
            button.style.left = scroll.worldBound.x - root.worldBound.x;
            button.style.top = scroll.worldBound.yMax - root.worldBound.y + 2 + below;
        }

        // Why the squad dropdown has (or hasn't) the command, logged when it changes,
        // so a build whose squad screens differ shows where the match stops.
        private string _squadMenuNote;

        private void NoteSquadMenu(string note)
        {
            if (note == _squadMenuNote)
                return;
            _squadMenuNote = note;
            Log.LogInfo("Squad menu: " + note);
        }

        private static string Ancestry(VisualElement element)
        {
            var names = new List<string>();
            for (var e = element; e != null && names.Count < 70; e = e.parent)
                names.Add((string.IsNullOrEmpty(e.name) ? "?" : e.name) + ":" + e.GetType().Name);
            return string.Join(" < ", names);
        }

        private void RemoveSquadMenuButton()
        {
            if (_squadMenuButton != null && _squadMenuButton.parent != null)
                _squadMenuButton.RemoveFromHierarchy();
            if (_agedMenuButton != null && _agedMenuButton.parent != null)
                _agedMenuButton.RemoveFromHierarchy();
            _squadMenuButton = null;
            _agedMenuButton = null;
            _squadMenuList = null;
        }

        private Button _agedMenuButton;

        // The players whose RegenerateFM face was made two or more years ago,
        // by the age FaceHistory noted (a face whose age wasn't noted, or that
        // was made for someone else with the same ID, isn't counted).
        private List<SquadCandidate> AgedCandidates(IEnumerable<SquadCandidate> candidates)
        {
            var aged = new List<SquadCandidate>();
            string folder = GraphicsFolder();
            int? year = GameYear(CurrentRoot());
            foreach (var candidate in candidates)
            {
                if (!candidate.Address.StartsWith("person_", StringComparison.Ordinal) || !RowPersonId(candidate.Address, out long id))
                    continue;
                string personId = IdText(id);
                string owner = FaceHistory.Owner(folder, personId);
                if (owner != null && !FaceHistory.SameOwner(owner, candidate.Name) && !SameName(candidate.Name, owner))
                    continue;
                if (AgedFaces.IsAged(FaceHistory.Age(folder, personId), candidate.Age, FaceHistory.GameYear(folder, personId), year))
                    aged.Add(candidate);
            }
            aged.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return aged;
        }

        // An Update aged faces… scan has read the list: the confirmation, or why there's nothing to do.
        private void FinishAgeingScan(SquadScan scan, bool complete)
        {
            if (!complete)
            {
                if (scan.Quiet)
                    CancelSquadScan();
                else if (scan.Status != null)
                    scan.Status.text = Text.T("Scan incomplete ({0} of {1} players). No images have been requested.", scan.Portraits.Count, scan.ExpectedCount);
                return;
            }
            var aged = AgedCandidates(scan.Portraits.Values);
            Log.LogInfo("RegenerateFM aged faces: " + aged.Count + " of " + scan.Portraits.Count + " players" +
                        (aged.Count > 0 ? " (" + string.Join(", ", aged.ConvertAll(candidate => candidate.Name)) + ")" : ""));
            if (aged.Count == 0)
            {
                if (scan.Quiet)
                    CancelSquadScan();
                else if (scan.Status != null)
                    scan.Status.text = Text.T("None of the {0} players has a face made two or more years ago. No images have been requested.", scan.Portraits.Count);
                return;
            }
            ShowSquadConfirmation(new SquadOffer { Kind = ListKind.Players, Missing = aged, Count = scan.Portraits.Count, Team = scan.Team,
                                                   Ageing = true, Seasonal = scan.Quiet }, false);
        }

        // "3 of 24 players have faces made two or more years ago."
        private static string AgedText(int aged, int count) =>
            aged == 1 ? Text.T("{0} of {1} players has a face made two or more years ago, when they were younger.", aged, count)
                      : Text.T("{0} of {1} players have faces made two or more years ago, when they were younger.", aged, count);

        // The squad's player table. FM26 26.3.2 shows it on Squad > Overview
        // (SquadScreen > PlayerTableContainer). The Demo's Overview is a tile
        // dashboard instead, which stays in the tree after you leave it; its
        // First Team and Under 21s pages are a TeamSquadReport with a "playertable".
        // FM26 26.3.2 keeps Squad > Overview laid out under a team page, and reuses one
        // TeamSquadReport for every team (hidden, display None, when not shown), so a
        // shown team page is preferred.
        private static VisualElement SquadTable(VisualElement root)
        {
            // Only the page on top: a squad page left beneath the staff list isn't shown.
            root = TopPage(root) ?? root;
            if (FindNamed(root, "TeamSquadReport") is VisualElement report && FindNamed(report, "playertable") is VisualElement teamTable)
                return teamTable;
            if (FindNamed(root, "SquadScreen") is VisualElement screen)
            {
                if (FindNamed(root, "PlayerTableContainer") is VisualElement table)
                    return table;
                // FM27's Overview has a "playertable" of its own, in its FirstTeamOverview.
                if (Fm27 && FindNamed(screen, "playertable") is VisualElement overviewTable)
                    return overviewTable;
            }
            return null;
        }

        // Squad > Overview's own table is inside its SquadScreen; a team page's
        // isn't, even when Squad > Overview, once opened, stays laid out beside it.
        private static bool InSquadScreen(VisualElement element)
        {
            for (var e = element; e != null; e = e.parent)
                if (e.name == "SquadScreen")
                    return true;
            return false;
        }

        // The batch's player list: on the team page it started from (ReturnTab), else Squad > Overview's.
        private static ScrollView BatchList(SquadBatch batch)
        {
            var root = CurrentRoot();
            if (batch.Kind == ListKind.Staff)
                return StaffScroll(root);
            if (batch.ReturnTab != null && SquadPageTeam(root) != batch.ReturnTab)
                return null;
            return FindScroll(SquadTable(root));
        }

        private static ScrollView FindScroll(VisualElement element)
        {
            if (element == null)
                return null;
            var scroll = element.TryCast<ScrollView>();
            if (scroll != null && (FindNamed(scroll, "NameButton") != null || FindNamed(scroll, Fm27NameTemplate) != null))
                return scroll;
            for (int i = 0; i < element.hierarchy.childCount; i++)
            {
                var found = FindScroll(element.hierarchy.ElementAt(i));
                if (found != null)
                    return found;
            }
            return null;
        }

        private void StartSquadScan(ListKind kind, bool ageing = false, bool quiet = false)
        {
            if (_pending != null || WaitingForGraphics || _squadScan != null || _squadBatch != null)
            {
                Log.LogWarning("Squad scan cannot start while another RegenerateFM operation is active");
                return;
            }
            if (!KeyReady(() => StartSquadScan(kind, ageing, quiet)))
                return;
            try
            {
                CurrentSettings();
            }
            catch (Exception error)
            {
                Log.LogWarning(error.Message);
                ShowDialog(error.Message, Text.T("Close"), () => CancelSquadScan());
                return;
            }
            var list = ListScroll(kind, CurrentRoot());
            if (list == null)
            {
                Log.LogWarning("The " + Plural(kind) + " list was not found; no image request was made");
                return;
            }
            var status = ShowDialog(ageing ? Text.T("Looking for faces made two or more years ago…")
                : kind == ListKind.Staff ? Text.T("Scanning staff portraits…") : Text.T("Scanning squad portraits…"),
                Text.T("Cancel"), () => CancelSquadScan());
            _squadScan = new SquadScan { Kind = kind, Status = status, Team = kind == ListKind.Players ? ListTeam(list) : null,
                                         Ageing = ageing, Quiet = quiet };
            BeginScan(_squadScan, list);
        }

        // How many the list should have: FM26's count for the staff table; for a
        // squad, "Players (28)" on the first team, "U21 Squad Players (21)" on youth
        // teams. 0 if not found: the scan still runs, but nothing can be generated.
        private int ExpectedCount(ListKind kind, ScrollView list)
        {
            if (kind == ListKind.Staff)
                return StaffCount(list);
            var table = SquadTable(CurrentRoot());
            if (table == null)
                return 0;
            foreach (var value in TextValues(table.parent))
            {
                var match = Regex.Match(value, @"^(?:Senior Squad |U\d{2} Squad |Squad )?Players\s*\((\d+)\)$");
                if (match.Success && int.TryParse(match.Groups[1].Value, out int expected))
                    return expected;
            }
            var texts = TextValues(table.parent);
            // In another language, FM27 may give the count in brackets after the
            // team's name, full-width in Chinese and Japanese ("トップチーム選手（23）").
            for (int i = 0; i < Math.Min(3, texts.Count); i++)
            {
                var bracketed = Regex.Match(texts[i], @"[(（]\s*([0-9]+)\s*[)）]$");
                if (bracketed.Success && int.TryParse(bracketed.Groups[1].Value, out int counted))
                    return counted;
            }
            // Otherwise the count under the team's name ("Kadergröße: 23"),
            // its only number. On Squad > Overview, FM27 shows the team's heading
            // ("Erste Mannschaft") above its name; a team's own page doesn't, and
            // its third text ("Kaderinfo") has no number.
            foreach (int under in Fm27 ? new[] { 2, 1 } : new[] { 1 })
                if (texts.Count > under && Regex.Matches(texts[under], @"\d+") is var numbers && numbers.Count == 1 &&
                    int.TryParse(numbers[0].Value, out int shown))
                    return shown;
            Log.LogWarning("Squad player count was not found near the table; texts: " +
                string.Join(" | ", texts.GetRange(0, Math.Min(40, texts.Count))));
            return 0;
        }

        private void BeginScan(SquadScan scan, ScrollView list)
        {
            scan.Finding = false;
            scan.List = list;
            scan.OriginalY = list.scrollOffset.y;
            scan.ExpectedCount = ExpectedCount(scan.Kind, list);
            scan.TopReadyUtc = System.DateTime.UtcNow.AddSeconds(1);
            list.scrollOffset = new Vector2(list.scrollOffset.x, 0);
            Log.LogInfo("RegenerateFM " + Plural(scan.Kind) + " portrait scan started (" + scan.ExpectedCount + " listed)");
        }

        private void PollSquadScan()
        {
            var scan = _squadScan;
            if (scan == null)
                return;
            if (scan.Finding)
            {
                FindScanList(scan);
                return;
            }
            if (scan.List.parent == null || ListScroll(scan.Kind, CurrentRoot()) == null)
            {
                if (scan.Offer != null)
                    OtherListFailed(scan, scan.Kind == ListKind.Staff
                        ? Text.T("its staff list closed while it was being read")
                        : Text.T("its players list closed while it was being read"));
                else
                    CancelSquadScan();
                return;
            }
            if (scan.AwaitTop)
            {
                if (scan.List.scrollOffset.y > 2f)
                    scan.List.scrollOffset = new Vector2(scan.List.scrollOffset.x, 0);
                if (scan.List.scrollOffset.y > 2f || System.DateTime.UtcNow < scan.TopReadyUtc)
                    return;
                scan.AwaitTop = false;
            }
            var listView = FindNamed(scan.List, "View");
            if (listView == null)
                throw new InvalidOperationException("Squad rows disappeared while scanning");
            for (int i = 0; i < listView.hierarchy.childCount; i++)
            {
                var row = listView.hierarchy.ElementAt(i);
                var candidate = ReadCandidate(scan.Kind, row);
                if (candidate == null)
                    continue;
                scan.Portraits[candidate.Key] = candidate;
                if (IsDefaultPortrait(candidate.Address))
                    scan.Missing.Add(candidate.Key);
                else
                    scan.Missing.Remove(candidate.Key);
            }
            scan.Steps++;
            if (scan.Status != null)
                scan.Status.text = scan.Kind == ListKind.Staff
                    ? Text.T("Scanning portraits… {0} staff checked", scan.Portraits.Count)
                    : Text.T("Scanning portraits… {0} players checked", scan.Portraits.Count);
            float currentY = scan.List.scrollOffset.y;
            float maxY = Math.Max(0f, scan.List.contentContainer.layout.height -
                                    scan.List.contentViewport.layout.height);
            if (scan.Steps > 200)
                throw new InvalidOperationException("Squad scan exceeded 200 steps");
            if (currentY >= maxY - 2f || (scan.LastY >= 0 && Math.Abs(currentY - scan.LastY) < 1f))
            {
                // A squad's filter can add another team's players (its U19s) that
                // the count above the table leaves out. The list is then read again
                // until a pass finds no one new, rather than to that count.
                bool beyondCount = scan.ExpectedCount > 0 && scan.Portraits.Count > scan.ExpectedCount;
                bool foundMore = scan.Portraits.Count > scan.ReadBeforePass;
                // Rows that were still blank (names arrive after the rows on the
                // Demo) were skipped; another pass from the top picks them up.
                if (beyondCount ? foundMore && scan.Passes < 4
                                : scan.ExpectedCount > 0 && scan.Portraits.Count < scan.ExpectedCount && scan.Passes < 3)
                {
                    scan.Passes++;
                    scan.ReadBeforePass = scan.Portraits.Count;
                    scan.LastY = -1;
                    scan.AwaitTop = true;
                    scan.TopReadyUtc = System.DateTime.UtcNow.AddSeconds(1);
                    scan.List.scrollOffset = new Vector2(scan.List.scrollOffset.x, 0);
                    Log.LogInfo("Scan read " + scan.Portraits.Count + " of " + scan.ExpectedCount + " " + Plural(scan.Kind) +
                                (beyondCount ? " (more than counted)" : "") + "; scanning again (pass " + scan.Passes + ")");
                    return;
                }
                scan.List.scrollOffset = new Vector2(scan.List.scrollOffset.x, scan.OriginalY);
                _squadScan = null;
                Log.LogInfo("RegenerateFM " + Plural(scan.Kind) + " scan finished: " + scan.Portraits.Count +
                            " of " + scan.ExpectedCount + ", " + scan.Missing.Count + " missing portraits");
                bool complete = scan.ExpectedCount > 0 && (scan.Portraits.Count == scan.ExpectedCount || beyondCount && !foundMore);
                var missing = new List<SquadCandidate>();
                foreach (var key in scan.Missing)
                    missing.Add(scan.Portraits[key]);
                missing.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                if (scan.Ageing)
                {
                    FinishAgeingScan(scan, complete);
                    return;
                }
                if (scan.Offer != null)
                {
                    if (!complete)
                    {
                        OtherListFailed(scan, scan.Kind == ListKind.Staff
                            ? Text.T("only {0} of its {1} staff could be read", scan.Portraits.Count, scan.ExpectedCount)
                            : Text.T("only {0} of its {1} players could be read", scan.Portraits.Count, scan.ExpectedCount));
                        return;
                    }
                    scan.Offer.OtherMissing = missing;
                    scan.Offer.OtherCount = scan.Portraits.Count;
                    ShowSquadConfirmation(scan.Offer, true);
                    return;
                }
                if (!complete)
                {
                    if (scan.Status != null)
                        scan.Status.text = scan.Kind == ListKind.Staff
                            ? Text.T("Scan incomplete ({0} of {1} staff). No images have been requested.", scan.Portraits.Count, scan.ExpectedCount)
                            : Text.T("Scan incomplete ({0} of {1} players). No images have been requested.", scan.Portraits.Count, scan.ExpectedCount);
                    return;
                }
                ShowSquadConfirmation(new SquadOffer { Kind = scan.Kind, Missing = missing, Count = scan.Portraits.Count, Team = scan.Team }, false);
                return;
            }
            scan.LastY = currentY;
            scan.List.scrollOffset = new Vector2(scan.List.scrollOffset.x,
                Math.Min(maxY, currentY + Math.Max(60f, scan.List.contentViewport.layout.height * 0.35f)));
        }

        // A narrow squad list shortens a name to its initial ("B. Cotter", at
        // 1024x768); the profile header has it in full ("Barry Cotter").
        private static bool SameName(string listed, string full)
        {
            if (string.Equals(listed, full, StringComparison.OrdinalIgnoreCase))
                return true;
            int dot = listed.IndexOf(". ", StringComparison.Ordinal);
            if (dot < 1 || dot > 3 || full == null)
                return false;
            string rest = listed.Substring(dot + 2);
            return full.Length > rest.Length + 2 &&
                   full.StartsWith(listed.Substring(0, 1), StringComparison.OrdinalIgnoreCase) &&
                   full.EndsWith(" " + rest, StringComparison.OrdinalIgnoreCase);
        }

        // A squad row's player name: FM26's NameButton; in FM27 a link in this
        // template, which opens the player when clicked like a staff name.
        private const string Fm27NameTemplate = "player-name-button-template";

        // The link that opens the player: the row's click stops here, so the row
        // isn't ticked as well.
        private static VisualElement NavigableLinkIn(VisualElement element)
        {
            if (element == null)
                return null;
            if (element.GetIl2CppType().Name == "NavigableLink")
                return element;
            for (int i = 0; i < element.hierarchy.childCount; i++)
                if (NavigableLinkIn(element.hierarchy.ElementAt(i)) is VisualElement link)
                    return link;
            return null;
        }

        private static VisualElement RowName(VisualElement row) => FindNamed(row, "NameButton") ?? FindNamed(row, Fm27NameTemplate);

        private static SquadCandidate ReadSquadCandidate(VisualElement row)
        {
            var name = FirstText(RowName(row));
            var image = FindNamed(row, "PersonImage")?.TryCast<SI.UI.Image>();
            if (string.IsNullOrWhiteSpace(name) || image == null)
                return null;
            // Position and age follow the name. Cells before it, such as First Team's
            // Inf tags ("Wnt"), can be drawn after the row, so the key starts at the name.
            var values = TextValues(row);
            int at = values.IndexOf(name);
            var position = at >= 0 && at + 1 < values.Count ? values[at + 1] : "";
            int.TryParse(at >= 0 && at + 2 < values.Count ? values[at + 2] : "", out int age);
            return new SquadCandidate
            {
                Key = name + "|" + position + "|" + age,
                Name = name, Age = age, Address = image.m_imageAddressableID?.ToString() ?? ""
            };
        }

        // "12 of 23 players have no portrait", with a tick box for the club's other
        // list. Ticking it counts that list first (FindScanList), so the faces of
        // both are in the total before anything is requested.
        private void ShowSquadConfirmation(SquadOffer offer, bool include)
        {
            include = include && offer.OtherMissing != null;
            var missing = new List<SquadCandidate>(offer.Missing);
            if (include)
                missing.AddRange(offer.OtherMissing);
            // With RegenerateFM credits, the balance comes first, so a batch the
            // credits don't cover says so before any face is requested.
            if (missing.Count > 0 && !offer.BalanceChecked && StartSquadBalance(offer, include))
                return;
            // How many faces the credits cover, when that's fewer than are missing.
            int? covered = offer.Balance != null && offer.Balance.Credits < missing.Count ? Math.Max(0, offer.Balance.Credits) : (int?)null;
            string text = offer.Seasonal ? Text.T("A new season:") + " " + AgedText(offer.Missing.Count, offer.Count)
                        : offer.Ageing ? AgedText(offer.Missing.Count, offer.Count)
                                       : MissingText(offer.Missing.Count, offer.Count, offer.Kind, false);
            if (offer.Ageing)
            {
            }
            else if (include)
                text += " " + MissingText(offer.OtherMissing.Count, offer.OtherCount, Other(offer.Kind), true);
            else if (offer.OtherProblem != null)
                text += " " + (Other(offer.Kind) == ListKind.Staff
                    ? Text.T("Couldn't count the club's staff: {0}.", offer.OtherProblem)
                    : Text.T("Couldn't count the first team's players: {0}.", offer.OtherProblem));
            text += " " + (missing.Count == 0 ? Text.T("No images have been requested.")
                : covered.HasValue ? Credits.ShortText(covered.Value, missing.Count)
                : offer.Ageing ? (missing.Count == 1 ? Text.T("Update {0} face? Each face makes one billed API request.", missing.Count)
                                                     : Text.T("Update {0} faces? Each face makes one billed API request.", missing.Count))
                : missing.Count == 1 ? Text.T("Generate {0} face? Each face makes one billed API request.", missing.Count)
                : Text.T("Generate {0} faces? Each face makes one billed API request.", missing.Count));
            ShowDialog(text, Text.T("Cancel"), () => CancelSquadScan());
            int at = 1;
            var other = Plural(Other(offer.Kind));
            if (!offer.Ageing)
                _squadDialog.Insert(at++, TickBox(IncludeText(Other(offer.Kind), include ? null : offer.OtherMissing?.Count), include, () =>
            {
                if (include)
                    ShowSquadConfirmation(offer, false);
                else if (offer.OtherMissing != null)
                    ShowSquadConfirmation(offer, true);
                else
                    CountOtherList(offer);
            }));
            // Short of credits: as many faces as they cover, if any, or Buy credits.
            int faces = covered ?? missing.Count;
            if (faces > 0)
            {
                var generate = new Button((Il2CppSystem.Action)(System.Action)(() => StartSquadBatch(missing, offer.Team, faces, offer.Ageing)))
                {
                    text = offer.Ageing ? (faces == 1 ? Text.T("Update {0} face", faces) : Text.T("Update {0} faces", faces))
                                        : faces == 1 ? Text.T("Generate {0} face", faces) : Text.T("Generate {0} faces", faces),
                    focusable = false
                };
                generate.style.height = 34;
                generate.style.marginTop = 10;
                generate.style.color = Color.white;
                generate.style.backgroundColor = new Color(0.38f, 0.10f, 0.60f, 1f);
                _squadDialog.Insert(at++, generate);
            }
            if (covered.HasValue)
            {
                string shortText = Credits.ShortText(covered.Value, missing.Count);
                var buy = new Button((Il2CppSystem.Action)(System.Action)(() =>
                {
                    CancelSquadScan();
                    ShowKeyDialog(shortText, null, signedIn: true, forBatch: true);
                }))
                { text = Text.T("Buy credits"), focusable = false };
                buy.style.height = 34;
                buy.style.marginTop = faces > 0 ? 6 : 10;
                _squadDialog.Insert(at, buy);
            }
            Log.LogInfo("RegenerateFM confirmation ready: " + offer.Missing.Count + " " + Plural(offer.Kind) +
                        (include ? " and " + offer.OtherMissing.Count + " " + other : "") + " missing portraits" +
                        (offer.Balance != null ? "; " + offer.Balance.Credits + " RegenerateFM credits" : ""));
        }

        // Reads the RegenerateFM credits balance for a confirmation, off the main
        // thread (PollSquadBalance shows the confirmation again once it's
        // known). False, with nothing to read, for an OpenAI key.
        private bool StartSquadBalance(SquadOffer offer, bool include)
        {
            offer.BalanceChecked = true;
            string key = null;
            try { key = KeyStore.Load(KeyStore.DefaultPath); } catch (Exception) { }
            if (!Credits.IsToken(key))
                return false;
            string service;
            try
            {
                service = CreditsServiceUrl();
            }
            catch (ArgumentException error)
            {
                Log.LogWarning(error.Message);
                return false;
            }
            ShowDialog(Text.T("Checking your RegenerateFM credits…"), Text.T("Cancel"), () => CancelSquadScan());
            _squadBalance = Task.Run(() => Credits.Balance(service, key));
            _squadBalanceOffer = offer;
            _squadBalanceInclude = include;
            return true;
        }

        private void PollSquadBalance()
        {
            var balance = _squadBalance;
            if (balance == null || !balance.IsCompleted)
                return;
            var offer = _squadBalanceOffer;
            bool include = _squadBalanceInclude;
            _squadBalance = null;
            _squadBalanceOffer = null;
            try
            {
                offer.Balance = balance.GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                // Without the balance, the confirmation is as it is with an OpenAI key.
                Log.LogWarning("Could not read the RegenerateFM credits balance: " + error.Message);
            }
            if (_squadDialog == null || _squadDialog.parent == null)
                return;
            ShowSquadConfirmation(offer, include);
        }

        // "12 of 23 players have no portrait", "All of the club's 19 staff have portraits."
        private static string MissingText(int missing, int count, ListKind kind, bool other)
        {
            bool staff = kind == ListKind.Staff;
            if (missing == 0)
                return other
                    ? staff ? Text.T("All of the club's {0} staff have portraits.", count) : Text.T("All of the first team's {0} players have portraits.", count)
                    : staff ? Text.T("All {0} staff have portraits.", count) : Text.T("All {0} players have portraits.", count);
            if (missing == 1)
                return other
                    ? staff ? Text.T("{0} of the club's {1} staff has no portrait.", missing, count) : Text.T("{0} of the first team's {1} players has no portrait.", missing, count)
                    : staff ? Text.T("{0} of {1} staff has no portrait.", missing, count) : Text.T("{0} of {1} players has no portrait.", missing, count);
            return other
                ? staff ? Text.T("{0} of the club's {1} staff have no portrait.", missing, count) : Text.T("{0} of the first team's {1} players have no portrait.", missing, count)
                : staff ? Text.T("{0} of {1} staff have no portrait.", missing, count) : Text.T("{0} of {1} players have no portrait.", missing, count);
        }

        // The tick box for the club's other list, with how many of it have no portrait once counted.
        private static string IncludeText(ListKind kind, int? missing)
        {
            if (kind == ListKind.Staff)
                return missing.HasValue ? Text.T("Include the club's staff ({0} without a portrait)", missing.Value) : Text.T("Include the club's staff");
            return missing.HasValue ? Text.T("Include the first team's players ({0} without a portrait)", missing.Value) : Text.T("Include the first team's players");
        }

        // A tick box as a row: FM26's panels don't style UI Toolkit's Toggle.
        private static VisualElement TickBox(string text, bool ticked, Action toggled)
        {
            var row = new Button((Il2CppSystem.Action)(System.Action)(toggled)) { text = "", focusable = false };
            // The box starts the line: at the right in Arabic.
            row.style.flexDirection = Text.RightToLeft ? FlexDirection.RowReverse : FlexDirection.Row;
            row.style.alignItems = Align.Center;
            row.style.marginTop = 12;
            row.style.paddingLeft = 0;
            row.style.backgroundColor = new Color(0, 0, 0, 0);
            row.style.borderTopWidth = row.style.borderBottomWidth = row.style.borderLeftWidth = row.style.borderRightWidth = 0;
            var box = new VisualElement { pickingMode = PickingMode.Ignore };
            box.style.width = box.style.height = 16;
            if (Text.RightToLeft)
                box.style.marginLeft = 8;
            else
                box.style.marginRight = 8;
            box.style.flexShrink = 0;
            box.style.borderTopWidth = box.style.borderBottomWidth = box.style.borderLeftWidth = box.style.borderRightWidth = 2;
            box.style.borderTopColor = box.style.borderBottomColor = box.style.borderLeftColor = box.style.borderRightColor = Color.white;
            box.style.backgroundColor = ticked ? new Color(0.62f, 0.36f, 0.95f, 1f) : new Color(0, 0, 0, 0);
            var label = new Label(text) { pickingMode = PickingMode.Ignore };
            label.style.color = Color.white;
            label.style.whiteSpace = WhiteSpace.Normal;
            label.style.flexShrink = 1;
            // A Button centres its text; a label that wraps ("Spieler der ersten
            // Mannschaft einbeziehen") reads from the box instead.
            label.style.unityTextAlign = Text.RightToLeft ? TextAnchor.MiddleRight : TextAnchor.MiddleLeft;
            row.Add(box);
            row.Add(label);
            return row;
        }

        // Ticking the box: go to the club's other list and read it.
        private void CountOtherList(SquadOffer offer)
        {
            var kind = Other(offer.Kind);
            var status = ShowDialog(kind == ListKind.Staff ? Text.T("Opening the club's staff…") : Text.T("Opening the first team's players…"),
                Text.T("Cancel"), () => CancelSquadScan());
            _squadScan = new SquadScan { Kind = kind, Offer = offer, Status = status, Finding = true };
            Log.LogInfo("RegenerateFM counting the club's " + Plural(kind));
        }

        private void FindScanList(SquadScan scan)
        {
            var list = ListScroll(scan.Kind, CurrentRoot());
            var now = System.DateTime.UtcNow;
            if (list != null && now >= scan.NextStepUtc)
            {
                BeginScan(scan, list);
                return;
            }
            if (now - scan.StartedUtc > TimeSpan.FromSeconds(30))
            {
                OtherListFailed(scan, scan.Kind == ListKind.Staff
                    ? Text.T("its staff list didn't open") : Text.T("its players list didn't open"));
                return;
            }
            if (list != null || now < scan.NextStepUtc)
                return;
            var step = StepToList(scan.Kind);
            Log.LogInfo("Finding the club's " + Plural(scan.Kind) + ": " + step);
            // A page takes a moment to open and fill in.
            scan.NextStepUtc = now.AddSeconds(2);
        }

        private void OtherListFailed(SquadScan scan, string problem)
        {
            Log.LogWarning("RegenerateFM couldn't count the club's " + Plural(scan.Kind) + ": " + problem);
            _squadScan = null;
            scan.Offer.OtherProblem = problem;
            ShowSquadConfirmation(scan.Offer, false);
        }

        // limit: the most faces to make (as many as the credits cover).
        private void StartSquadBatch(List<SquadCandidate> missing, string team, int limit = int.MaxValue, bool update = false)
        {
            if (missing.Count == 0 || limit <= 0 || _pending != null || WaitingForGraphics || _squadBatch != null)
                return;
            var root = CurrentRoot();
            // The list on screen first, then the other.
            var shown = StaffScroll(root) != null ? ListKind.Staff : ListKind.Players;
            var queue = new List<SquadCandidate>(missing.FindAll(candidate => candidate.Kind == shown));
            queue.AddRange(missing.FindAll(candidate => candidate.Kind != shown));
            if (queue.Count > limit)
                queue.RemoveRange(limit, queue.Count - limit);
            var list = ListScroll(queue[0].Kind, root);
            ImageSettings settings;
            try
            {
                settings = CurrentSettings();
            }
            catch (Exception error)
            {
                Log.LogWarning(error.Message);
                ShowDialog(error.Message, Text.T("Close"), () => CancelSquadScan());
                return;
            }
            var status = ShowDialog(update ? Text.T("Opening the first player…")
                : queue[0].Kind == ListKind.Staff ? Text.T("Opening the first missing member of staff…") : Text.T("Opening the first missing player…"),
                Text.T("Stop after current face"), () => RequestStopSquadBatch());
            var batch = new SquadBatch { Status = status, Settings = settings, Team = team, Update = update };
            batch.Queue.AddRange(queue);
            _squadBatch = batch;
            if (list == null)
                SetBatchStage(batch, SquadStage.FindList);
            else
                UseBatchList(batch, list);
            Log.LogInfo("RegenerateFM batch started for " + queue.Count + " faces (" +
                        queue.FindAll(candidate => candidate.Kind == ListKind.Players).Count + " players, " +
                        queue.FindAll(candidate => candidate.Kind == ListKind.Staff).Count + " staff)" +
                        (batch.ReturnByBack ? " (returning with Back)" : ""));
        }

        // The batch's list for its current kind, found: a squad page is returned
        // to as it was opened (Back from a team page), the staff table with Back.
        private static void UseBatchList(SquadBatch batch, ScrollView list)
        {
            batch.List = list;
            batch.SearchSteps = 0;
            batch.LastY = -1;
            if (batch.Kind == ListKind.Players)
            {
                batch.ReturnTab = SquadPageTeam(CurrentRoot());
                batch.ReturnByBack = !InSquadScreen(list);
            }
            list.scrollOffset = new Vector2(list.scrollOffset.x, 0);
            SetBatchStage(batch, SquadStage.FindPlayer);
        }

        // Between the batch's lists: a step each two seconds towards the next.
        private void FindBatchList(SquadBatch batch)
        {
            var list = ListScroll(batch.Kind, CurrentRoot());
            var now = System.DateTime.UtcNow;
            batch.Status.text = batch.Kind == ListKind.Staff
                ? Text.T("{0} faces done. Opening the club's staff…", batch.Completed)
                : Text.T("{0} faces done. Opening the first team's players…", batch.Completed);
            if (now < batch.NextStepUtc)
                return;
            // Another team's players (the Club Site's first team, or Squad >
            // Overview's own table on the way to a youth team's tab) aren't the batch's.
            bool otherTeam = list != null && batch.Kind == ListKind.Players && batch.Team != null && ListTeam(list) != batch.Team;
            if (list != null && !otherTeam)
            {
                UseBatchList(batch, list);
                return;
            }
            string step = otherTeam ? StepToTeam(batch) : StepToList(batch.Kind);
            if (step == null)
            {
                Log.LogInfo("No tab for " + batch.Team + " beside Squad > Overview");
                StopSquadBatch((batch.Completed == 1
                    ? Text.T("Couldn't open {0}'s squad, so the batch stopped after {1} face. Open {0}'s squad again and choose Generate faces… for its players.", batch.Team, batch.Completed)
                    : Text.T("Couldn't open {0}'s squad, so the batch stopped after {1} faces. Open {0}'s squad again and choose Generate faces… for its players.", batch.Team, batch.Completed)) +
                    ScoutingNote(batch));
                return;
            }
            Log.LogInfo("Finding the club's " + Plural(batch.Kind) + ": " + step);
            batch.NextStepUtc = now.AddSeconds(2);
        }

        // The team page a players list is on, its heading's first text (as
        // SquadPageTeam), or null for Squad > Overview's own table.
        private static string ListTeam(ScrollView list)
        {
            if (list == null || InSquadScreen(list))
                return null;
            for (var element = list.parent; element != null; element = element.parent)
                if (element.name == "playertable")
                {
                    var texts = element.parent == null ? null : TextValues(element.parent);
                    return texts != null && texts.Count > 0 ? texts[0] : null;
                }
            return null;
        }

        // How long a team's tab has to open its page before the batch gives up on it.
        private static readonly TimeSpan TeamTabWait = TimeSpan.FromSeconds(10);

        // One step from another team's players towards the batch's team: in
        // Squad, its tab beside Overview; elsewhere, Squad first. Null once its
        // tab has been clicked without opening it (another club's youth team, say).
        private string StepToTeam(SquadBatch batch)
        {
            var tab = SquadTab(CurrentRoot(), batch.Team, out var label);
            if (tab != null)
            {
                if (batch.TeamTabClickedUtc is System.DateTime clicked)
                    return System.DateTime.UtcNow - clicked < TeamTabWait ? "waiting for " + batch.Team : null;
                batch.TeamTabClickedUtc = System.DateTime.UtcNow;
                tab.clickable.SimulateSingleClick(null);
                return "opened " + FirstText(label) + " for " + batch.Team;
            }
            var squad = SquadNavButton();
            if (squad == null)
                return null;
            squad.clickable.SimulateSingleClick(null);
            return "opened Squad";
        }

        private void PollSquadBatch()
        {
            var batch = _squadBatch;
            if (batch == null)
                return;
            // FM26 is throttled while it isn't the focused app (macOS draws a hidden
            // window very slowly), so a profile then takes far longer to fill in.
            // Time away doesn't count towards the batch's waits.
            if (!Application.isFocused)
            {
                if (!batch.UnfocusedSinceUtc.HasValue)
                {
                    batch.UnfocusedSinceUtc = System.DateTime.UtcNow;
                    batch.Status.text = Text.T("Paused while FM26 is in the background; return to FM26 to continue.");
                    Log.LogInfo("RegenerateFM squad batch paused: " + (Text.GameName ?? "FM26") + " is in the background");
                }
                return;
            }
            if (batch.UnfocusedSinceUtc.HasValue)
            {
                var away = System.DateTime.UtcNow - batch.UnfocusedSinceUtc.Value;
                batch.StageStartedUtc += away;
                batch.NextPlayerUtc += away;
                batch.UnfocusedSinceUtc = null;
                Log.LogInfo("RegenerateFM squad batch resumed after " + away.TotalSeconds.ToString("0") + " s in the background");
            }
            if (batch.StopAfterCurrent && batch.Stage != SquadStage.Request && batch.Stage != SquadStage.Refresh)
            {
                StopSquadBatch((batch.Completed == 1 ? Text.T("Stopped after {0} face.", batch.Completed)
                    : Text.T("Stopped after {0} faces.", batch.Completed)) + ScoutingNote(batch));
                return;
            }
            if (System.DateTime.UtcNow - batch.StageStartedUtc > TimeSpan.FromSeconds(45) &&
                batch.Stage != SquadStage.Request && batch.Stage != SquadStage.Refresh)
            {
                // FM26's Back history doesn't always hold the team page: after going
                // Back to it from Squad > Overview, Back from a profile opens the
                // Overview, and the team page can drop out of the history altogether.
                if (batch.Stage == SquadStage.AwaitSquad && batch.ReturnByBack)
                {
                    var team = batch.ReturnTab ?? Text.T("the team page");
                    StopSquadBatch((batch.Completed == 1
                        ? Text.T("FM26's Back button didn't return to {0}, so the batch stopped after {1} face. Open {0}'s squad again and choose Generate faces… for the rest.", team, batch.Completed)
                        : Text.T("FM26's Back button didn't return to {0}, so the batch stopped after {1} faces. Open {0}'s squad again and choose Generate faces… for the rest.", team, batch.Completed)) +
                        ScoutingNote(batch));
                }
                else
                    StopSquadBatch(Text.T("Timed out while navigating FM26. {0} faces were generated.", batch.Completed));
                return;
            }
            switch (batch.Stage)
            {
                case SquadStage.FindList:
                    FindBatchList(batch);
                    break;
                case SquadStage.FindPlayer:
                    FindBatchPlayer(batch);
                    break;
                case SquadStage.AwaitProfile:
                    CaptureBatchPlayer(batch);
                    break;
                case SquadStage.Request:
                    PollBatchRequest(batch);
                    break;
                case SquadStage.Refresh:
                    if (_graphicsLoadSerial != batch.GraphicsSerial)
                    {
                        batch.Completed++;
                        batch.NextPlayerUtc = System.DateTime.UtcNow.AddSeconds(5);
                        SetBatchStage(batch, SquadStage.ReturnToSquad);
                    }
                    else if (!WaitingForGraphics)
                        StopSquadBatch(Text.T("Graphics refresh failed after {0} completed faces. The last portrait was saved; restart FM26 to load it.", batch.Completed));
                    break;
                case SquadStage.ReturnToSquad:
                    ReturnToSquad(batch);
                    break;
                case SquadStage.AwaitSquad:
                    var list = BatchList(batch);
                    if (list == null && batch.Kind == ListKind.Players && batch.ReturnTab != null && !batch.TabClicked)
                        OpenSquadTab(batch);
                    // Back from a profile can leave your own club's Staff page on another tab.
                    if (list == null && batch.Kind == ListKind.Staff && TopPage(CurrentRoot())?.name == "ClubAllStaffTool" &&
                        System.DateTime.UtcNow >= batch.NextStepUtc)
                    {
                        Log.LogInfo("Returning to the staff list: " + StepToList(ListKind.Staff));
                        batch.NextStepUtc = System.DateTime.UtcNow.AddSeconds(2);
                    }
                    if (list != null)
                    {
                        var kind = batch.Kind;
                        batch.Index++;
                        batch.StaffClicked = 0;
                        if (batch.Index >= batch.Queue.Count)
                            StopSquadBatch((batch.Update
                                ? batch.Completed == 1 ? Text.T("Finished: {0} face updated.", batch.Completed) : Text.T("Finished: {0} faces updated.", batch.Completed)
                                : batch.Completed == 1 ? Text.T("Finished: {0} face generated.", batch.Completed)
                                : Text.T("Finished: {0} faces generated.", batch.Completed)) + ScoutingNote(batch) + CreditsLeftNote(batch));
                        else if (batch.Kind != kind)
                        {
                            batch.NextStepUtc = System.DateTime.UtcNow;
                            SetBatchStage(batch, SquadStage.FindList);
                        }
                        else
                            UseBatchList(batch, list);
                    }
                    break;
            }
        }

        private static void SetBatchStage(SquadBatch batch, SquadStage stage)
        {
            batch.Stage = stage;
            batch.StageStartedUtc = System.DateTime.UtcNow;
        }

        private void FindBatchPlayer(SquadBatch batch)
        {
            if (System.DateTime.UtcNow < batch.NextPlayerUtc)
            {
                batch.Status.text = Text.T("{0} faces done. Next face in {1} seconds; you can stop the batch.", batch.Completed,
                    Math.Ceiling((batch.NextPlayerUtc - System.DateTime.UtcNow).TotalSeconds)) + CreditsLeftNote(batch);
                return;
            }
            if (BatchList(batch) == null || batch.List?.parent == null)
                throw new InvalidOperationException("The " + Plural(batch.Kind) + " list changed before finding " + batch.Queue[batch.Index].Name);
            var target = batch.Queue[batch.Index];
            batch.Status.text = Text.T("Finding {0} ({1}/{2})…", target.Name, batch.Index + 1, batch.Queue.Count);
            var view = FindNamed(batch.List, "View");
            int readable = 0;
            for (int i = 0; view != null && i < view.hierarchy.childCount; i++)
            {
                var row = view.hierarchy.ElementAt(i);
                var candidate = ReadCandidate(target.Kind, row);
                if (candidate != null)
                    readable++;
                if (candidate == null || candidate.Key != target.Key)
                    continue;
                // A face to make that has appeared meanwhile; a face to update is there.
                if (!batch.Update && !IsDefaultPortrait(candidate.Address))
                {
                    Log.LogInfo("Skipping " + target.Name + ": portrait now exists");
                    SetBatchStage(batch, SquadStage.ReturnToSquad);
                    return;
                }
                if (target.Kind == ListKind.Staff)
                {
                    var name = FindText(row, target.Name);
                    if (name == null)
                        throw new InvalidOperationException("Staff name missing for " + target.Name);
                    // A click lands only on a row in view: the table lays out rows past its edge.
                    var shown = batch.List.contentViewport.worldBound;
                    if (name.worldBound.yMin < shown.yMin || name.worldBound.yMax > shown.yMax)
                    {
                        float most = Math.Max(0f, batch.List.contentContainer.layout.height - batch.List.contentViewport.layout.height);
                        float y = Math.Max(0f, Math.Min(most, batch.List.scrollOffset.y + name.worldBound.center.y - shown.center.y));
                        if (Math.Abs(y - batch.List.scrollOffset.y) > 1f)
                        {
                            batch.List.scrollOffset = new Vector2(batch.List.scrollOffset.x, y);
                            return;
                        }
                    }
                    SetBatchStage(batch, SquadStage.AwaitProfile);
                    // FM27's staff rows tick themselves too; an owner's name,
                    // which isn't a link, would leave the row ticked.
                    PointerClick(name, Fm27 ? name : null);
                    batch.StaffClicked++;
                    Log.LogInfo("Opened missing member of staff " + target.Name + " from the staff list" +
                                (batch.StaffClicked > 1 ? " (click " + batch.StaffClicked + ")" : ""));
                    return;
                }
                var button = FindNamed(row, "NameButton")?.TryCast<Button>();
                var link = button == null ? FindNamed(row, Fm27NameTemplate) : null;
                if (button == null && link == null)
                    throw new InvalidOperationException("Player link missing for " + target.Name);
                SetBatchStage(batch, SquadStage.AwaitProfile);
                if (button != null)
                    button.clickable.SimulateSingleClick(null);
                else
                    PointerClick(FindNamed(link, "primary-text") ?? link, NavigableLinkIn(link));
                Log.LogInfo("Opened missing player " + target.Name + " from squad row");
                return;
            }
            // A squad page that has just opened shows its rows before their names
            // (3-5 s on the Demo); wait for them rather than searching an empty list.
            if (readable == 0 && System.DateTime.UtcNow - batch.StageStartedUtc < TimeSpan.FromSeconds(20))
                return;
            float current = batch.List.scrollOffset.y;
            float max = Math.Max(0f, batch.List.contentContainer.layout.height -
                                   batch.List.contentViewport.layout.height);
            if (++batch.SearchSteps > 100)
                throw new InvalidOperationException("Could not find " + target.Name + " in the " + Plural(target.Kind) + " list");
            if (current >= max - 1f || (batch.LastY >= 0 && Math.Abs(current - batch.LastY) < 1f))
            {
                // A list that has just reopened can report no room to scroll before
                // its layout catches up, so sweep again from the top for a while.
                var searched = System.DateTime.UtcNow - batch.StageStartedUtc;
                if (searched >= TimeSpan.FromSeconds(15))
                    throw new InvalidOperationException("Could not find " + target.Name + " in the " + Plural(target.Kind) + " list (" +
                        readable + " rows readable, scroll " + current + " of " + max + ")");
                batch.LastY = -1;
                batch.List.scrollOffset = new Vector2(batch.List.scrollOffset.x, 0);
                return;
            }
            batch.LastY = current;
            batch.List.scrollOffset = new Vector2(batch.List.scrollOffset.x,
                Math.Min(max, current + Math.Max(60f, batch.List.contentViewport.layout.height * 0.35f)));
        }

        private void CaptureBatchPlayer(SquadBatch batch)
        {
            var target = batch.Queue[batch.Index];
            var header = FindNamed(CurrentRoot(), "ReportHeader");
            // A player-coach on the staff list opens as a player.
            bool asPlayer = IsPlayerOverview(CurrentRoot());
            if (header == null || !HeaderId(header, out long personId) || (target.Kind == ListKind.Players && !asPlayer))
            {
                // Not every name on the staff list is a link: clicking an owner's
                // only selects the row.
                if (target.Kind == ListKind.Staff && StaffScroll(CurrentRoot()) != null &&
                    batch.StaffClicked < StaffClicks && System.DateTime.UtcNow - batch.StageStartedUtc > StaffClickAgain)
                {
                    SetBatchStage(batch, SquadStage.FindPlayer);
                    return;
                }
                if (target.Kind == ListKind.Staff && StaffScroll(CurrentRoot()) != null &&
                    System.DateTime.UtcNow - batch.StageStartedUtc > StaffOpenWait)
                {
                    Log.LogInfo("Skipping " + target.Name + ": their name on the staff list doesn't open a profile");
                    batch.Unopened.Add(target.Name);
                    SetBatchStage(batch, SquadStage.ReturnToSquad);
                }
                return;
            }
            ProfileSnapshot profile;
            VisualElement picture;
            VisualElement root;
            // An incomplete header is retried until ProfileBindTimeout, so only
            // the last try logs it for diagnosis.
            bool retry = System.DateTime.UtcNow - batch.StageStartedUtc < ProfileBindTimeout;
            try
            {
                profile = asPlayer ? CaptureProfile(personId, out picture, out root, diagnose: !retry)
                                   : CaptureStaff(personId, out picture, out root, diagnose: !retry);
            }
            catch (NeedsScoutingException) when (System.DateTime.UtcNow - batch.StageStartedUtc >= ScoutingSettle)
            {
                // Hidden attributes, still hidden once the profile has settled: skip them.
                Log.LogInfo("Skipping " + target.Name + ": needs scouting first");
                batch.NeedsScouting++;
                SetBatchStage(batch, SquadStage.ReturnToSquad);
                return;
            }
            catch (InvalidOperationException) when (retry)
            {
                // FM creates the header before its bound name, stats and height
                // arrive; under Rosetta 2 on macOS that took more than 10 s.
                return;
            }
            if (!SameName(target.Name, profile.Name) || (target.Age > 0 && profile.Age != target.Age))
            {
                if (System.DateTime.UtcNow - batch.StageStartedUtc < ProfileBindTimeout)
                    return;
                throw new InvalidOperationException("Opened profile does not match " + target.Name + "; no image requested");
            }
            var address = FindNamed(picture, "PersonImage")?.TryCast<SI.UI.Image>()?.m_imageAddressableID?.ToString();
            // The picture's address can arrive after the rest of the profile.
            if (string.IsNullOrEmpty(address) && System.DateTime.UtcNow - batch.StageStartedUtc < ProfileBindTimeout)
                return;
            if (batch.Update ? !HasFace(picture) : !IsDefaultPortrait(address))
            {
                Log.LogInfo("Skipping " + target.Name + ": " + (batch.Update ? "no face to update" : "profile portrait is not missing") +
                            " (" + address + ")");
                SetBatchStage(batch, SquadStage.ReturnToSquad);
                return;
            }
            // Gender arrives through its own binding; give it a moment, then go
            // without (the prompt then rules out facial hair).
            if (profile.Gender == null && System.DateTime.UtcNow - batch.StageStartedUtc < GenderWait)
                return;
            // So does an FM27 staff member's nation name (CaptureStaff), and a
            // player's when the compact header shows only its code.
            if (Fm27 && (!asPlayer || IsNationCode(profile.Nationality)) && !NationById.ContainsKey(personId) &&
                System.DateTime.UtcNow - batch.StageStartedUtc < GenderWait)
                return;
            // And, in FM27, the second nationality (CaptureProfile, CaptureStaff)
            // or word that there is none. FM26 hasn't been checked for its
            // binding, so it takes the second nationality only if it has come.
            if (Fm27 && !SecondNationById.ContainsKey(personId) && System.DateTime.UtcNow - batch.StageStartedUtc < GenderWait)
                return;
            // And a player's full position, when the compact header abbreviates it.
            if (Fm27 && asPlayer && BoundText(header, Fm27PositionPath) == null && !PositionById.ContainsKey(personId) &&
                System.DateTime.UtcNow - batch.StageStartedUtc < GenderWait)
                return;
            if (profile.BiographyHeadline == null && _biographyCache.TryGetValue(personId, out string biography))
                profile.BiographyHeadline = biography;
            batch.PersonId = personId;
            if (batch.Update)
            {
                // The face shown, as Update face sends it; its texture can load
                // after the rest of the profile.
                byte[] reference;
                try
                {
                    reference = CaptureReferencePng(picture);
                }
                catch (Exception) when (retry)
                {
                    return;
                }
                batch.Status.text = Text.T("Updating {0} ({1}/{2})…", target.Name, batch.Index + 1, batch.Queue.Count);
                batch.Request = RequestPortrait(personId, profile, batch.Settings, "update", reference, IsNewgenPortrait(picture));
                SetBatchStage(batch, SquadStage.Request);
                Log.LogInfo("Player face update started for " + target.Name + " (" + personId + ")");
                return;
            }
            // A silhouette is a real person, unless RegenerateFM saw them as a newgen.
            FindKnownEthnicity(personId, null, profile, out bool newgen);
            profile.Likeness = !newgen;
            batch.Status.text = Text.T("Generating {0} ({1}/{2})…", target.Name, batch.Index + 1, batch.Queue.Count);
            batch.Request = RequestPortrait(personId, profile, batch.Settings);
            SetBatchStage(batch, SquadStage.Request);
            Log.LogInfo((asPlayer ? "Player" : "Staff") + " portrait request started for " + target.Name + " (" + personId + ")");
        }

        private void PollBatchRequest(SquadBatch batch)
        {
            if (!batch.Request.IsCompleted)
            {
                if (System.DateTime.UtcNow - batch.StageStartedUtc > GenerationTimeout)
                    StopSquadBatch(Text.T("Portrait request timed out for {0}", batch.Queue[batch.Index].Name));
                return;
            }
            var result = batch.Request.GetAwaiter().GetResult();
            if (!result.Success)
            {
                // Free faces used up: the game's own words, with what a pack costs.
                StopSquadBatch(Text.T("Portrait request failed for {0}: {1}", batch.Queue[batch.Index].Name,
                    result.FreeFaces > 0 ? Credits.FreeUsedText(result.FreeFaces) : result.Error));
                ShowKeyProblem(result);
                return;
            }
            Log.LogInfo("Squad portrait saved for " + batch.Queue[batch.Index].Name + " to " + result.GraphicsDir);
            batch.CreditsLeft = result.CreditsLeft;
            batch.Status.text = Text.T("Loading {0} into FM26…", batch.Queue[batch.Index].Name) + CreditsLeftNote(batch);
            batch.GraphicsSerial = _graphicsLoadSerial;
            if (!Refresh())
            {
                StopSquadBatch(Text.T("Portrait saved, but FM26 graphics refresh failed. Restart FM26 to load it."));
                return;
            }
            SetBatchStage(batch, SquadStage.Refresh);
        }

        // The team a TeamSquadReport page lists, its heading's first text, or null.
        private static string SquadPageTeam(VisualElement root)
        {
            var report = FindNamed(root, "TeamSquadReport");
            var table = report == null ? null : FindNamed(report, "playertable");
            var texts = table?.parent == null ? null : TextValues(table.parent);
            return texts != null && texts.Count > 0 ? texts[0] : null;
        }

        // Once Squad has opened the Overview (its SquadScreen, with no player table),
        // choose the batch's team in the squad navigation beside "Overview": the
        // team's own tab ("Atlanta United Academy"), or "First Team" for the club's.
        private void OpenSquadTab(SquadBatch batch)
        {
            var tab = SquadTab(CurrentRoot(), batch.ReturnTab, out var label);
            if (tab == null)
                return;
            batch.TabClicked = true;
            tab.clickable.SimulateSingleClick(null);
            Log.LogInfo("Opened " + FirstText(label) + " for " + batch.ReturnTab + " from Squad Overview");
        }

        // On Squad > Overview, the tab for this team beside it: the team's own,
        // else First Team. Null off Squad.
        private static Button SquadTab(VisualElement root, string team, out VisualElement label)
        {
            label = null;
            if (FindNamed(root, "SquadScreen") == null)
                return null;
            var nav = FindText(root, "First Team");
            while (nav != null && FindText(nav, "Overview") == null)
                nav = nav.parent;
            var firstTeam = nav == null ? null : FindText(nav, "First Team");
            if (nav == null)
                (nav, firstTeam) = SquadTabs(root);
            if (nav == null)
                return null;
            // English clubs label youth tabs by age ("Under 21s" for "Arsenal U21s").
            var age = Regex.Match(team ?? "", @"\bU(\d{2})s?$");
            label = FindText(nav, team) ??
                    (age.Success ? FindText(nav, "Under " + age.Groups[1].Value + "s") : null) ??
                    firstTeam;
            var button = label;
            while (button != null && button.TryCast<Button>() == null)
                button = button.parent;
            return button?.TryCast<Button>();
        }

        // The top navigation's Squad, which opens your own club's Squad > Overview.
        private static Button SquadNavButton()
        {
            var root = CurrentRoot();
            var button = FindText(root, "Squad") ?? FindNamed(FindNamed(root, "SquadButton"), "text");
            while (button != null && button.TryCast<Button>() == null)
                button = button.parent;
            return button?.TryCast<Button>();
        }

        private void ReturnToSquad(SquadBatch batch)
        {
            batch.TabClicked = false;
            if (BatchList(batch) != null)
            {
                SetBatchStage(batch, SquadStage.AwaitSquad);
                return;
            }
            if (batch.ReturnByBack || batch.Kind == ListKind.Staff)
            {
                Button back = null;
                var named = new List<VisualElement>();
                CollectNamed(CurrentRoot(), "BackButton", named);
                foreach (var element in named)
                    if (back == null && element.worldBound.width > 0)
                        back = element.TryCast<Button>();
                if (back == null)
                    throw new InvalidOperationException("FM26's Back button was not found (" + named.Count + " named BackButton)");
                batch.TabClicked = true;
                SetBatchStage(batch, SquadStage.AwaitSquad);
                back.clickable.SimulateSingleClick(null);
                Log.LogInfo("Went back to " + (batch.Kind == ListKind.Staff ? "the staff list" : batch.ReturnTab) +
                            " after " + batch.Queue[batch.Index].Name);
                return;
            }
            var nav = SquadNavButton();
            if (nav == null)
                throw new InvalidOperationException("Squad navigation button was not found");
            SetBatchStage(batch, SquadStage.AwaitSquad);
            nav.clickable.SimulateSingleClick(null);
            Log.LogInfo("Returned to Squad Overview after " + batch.Queue[batch.Index].Name);
        }

        // How many players the batch skipped because they need scouting, and the
        // staff it couldn't open, if any.
        private static string ScoutingNote(SquadBatch batch) =>
            (batch.NeedsScouting == 0 ? "" : " " + (batch.NeedsScouting == 1
                ? Text.T("{0} player needs scouting before RegenerateFM can make their face.", batch.NeedsScouting)
                : Text.T("{0} players need scouting before RegenerateFM can make their face.", batch.NeedsScouting))) +
            (batch.Unopened.Count == 0 ? "" : " " + (batch.Unopened.Count == 1
                ? Text.T("Skipped {0}: FM26's staff list doesn't link to their profile.", string.Join(", ", batch.Unopened))
                : Text.T("Skipped {0}: FM26's staff list doesn't link to their profiles.", string.Join(", ", batch.Unopened))));

        // " You have 12 credits left.", after the batch's last face made with credits; else "".
        private static string CreditsLeftNote(SquadBatch batch) =>
            batch.CreditsLeft == null ? "" : " " + Credits.LeftText(batch.CreditsLeft);

        private void StopSquadBatch(string message)
        {
            if (_squadBatch == null)
                return;
            Log.LogInfo("RegenerateFM squad batch: " + message);
            var status = _squadBatch.Status;
            _squadBatch = null;
            if (status != null && status.parent != null)
                status.text = message;
            // The batch's dialog becomes a message about where the batch ended (a
            // profile, after Stop), so leaving that page, not its start, closes it.
            _dialogPage = DialogPage(CurrentRoot());
            _dialogPageMisses = 0;
            var button = _squadDialog != null && _squadDialog.hierarchy.childCount > 1
                ? _squadDialog.hierarchy.ElementAt(1).TryCast<Button>() : null;
            if (button != null)
                button.text = Text.T("Close");
        }

        private void RequestStopSquadBatch()
        {
            var batch = _squadBatch;
            if (batch == null)
            {
                CancelSquadScan();
                return;
            }
            if (batch.Stage != SquadStage.Request && batch.Stage != SquadStage.Refresh)
            {
                StopSquadBatch((batch.Completed == 1 ? Text.T("Stopped after {0} face.", batch.Completed)
                    : Text.T("Stopped after {0} faces.", batch.Completed)) + ScoutingNote(batch));
                return;
            }
            batch.StopAfterCurrent = true;
            batch.Status.text = Text.T("Stopping after the current face finishes…");
            Log.LogInfo("RegenerateFM squad batch stop requested after " + batch.Completed + " completed faces");
        }

        private void CancelSquadScan()
        {
            if (_squadScan != null && _squadScan.List?.parent != null)
                _squadScan.List.scrollOffset = new Vector2(_squadScan.List.scrollOffset.x, _squadScan.OriginalY);
            _squadScan = null;
            // A balance still being read is for the confirmation closed here.
            _squadBalance = null;
            _squadBalanceOffer = null;
            if (_squadDialog != null && _squadDialog.parent != null)
                _squadDialog.RemoveFromHierarchy();
            _squadDialog = null;
        }
    }
}
