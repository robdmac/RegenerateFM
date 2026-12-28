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
    // Reading the open profile from FM26's screen and bindings: attributes, gender,
    // family, biography.
    public sealed partial class Plugin
    {
        // ``diagnose`` logs the header's texts when the profile is incomplete; a
        // squad batch turns it off while it waits for the header to fill in.
        private static ProfileSnapshot CaptureProfile(long playerId, out VisualElement picture, out VisualElement root,
                                                      bool diagnose = true)
        {
            picture = null;
            root = null;
            var documents = Resources.FindObjectsOfTypeAll<UIDocument>();
            foreach (var document in documents)
                if (Array.IndexOf(MainDocumentNames, document.name) >= 0)
                    root = document.rootVisualElement;
            if (root == null)
                throw new InvalidOperationException(Text.T("FM26 player UI was not found."));
            var header = FindNamed(root, "ReportHeader");
            if (header == null || header.worldBound.width < 800)
                throw new InvalidOperationException(Text.T("Open a player Overview before generating a face."));
            if (!HeaderId(header, out long visibleId))
                throw new InvalidOperationException(Text.T("Could not read this player's ID from the profile. Reopen it and try again."));
            if (visibleId != playerId)
                throw new InvalidOperationException(Text.T("Player profile changed; reopen it and try again."));
            picture = FindNamed(header, "PersonPicture");
            var banner = FindNamed(header, "report-player-banner-max");
            if (banner == null)
                banner = header;
            var profile = new ProfileSnapshot();
            // FM26's name box; FM27's frames have no numbers, so its name is read by its binding.
            if (Fm27)
                profile.Name = Fm27Name(header);
            else
                foreach (var value in TextValues(FindNamed(banner, "Frame 1000003381")))
                    if (!value.StartsWith("(ID:", StringComparison.OrdinalIgnoreCase))
                    {
                        profile.Name = value;
                        break;
                    }
            profile.Position = FirstText(FindNamed(banner, "Frame 1000003901")) ?? CompactPosition(banner);
            // FM27's compact header abbreviates the position, in the player's
            // language ("MD, M (GC)"): its full text is bound as the nation's is.
            if (Fm27 && string.IsNullOrWhiteSpace(profile.Position))
            {
                WatchPosition(header, playerId);
                profile.Position = BoundText(header, Fm27PositionPath) ??
                                   (PositionById.TryGetValue(playerId, out string position) ? position : null) ??
                                   ShortPosition(BoundText(header, Fm27ShortPositionPath));
            }
            profile.Club = FirstText(FindNamed(header, "PlayingTeam"));
            profile.Gender = HeaderGender(header, playerId);
            profile.Relatives = HeaderRelatives(header, playerId);
            // "PlayingTeam" is the contract club; a loaned player's header also
            // shows the loan club, so the face wears the kit they play in now.
            var loanClub = FirstText(FindNamed(header, "TeamAwayFromOrTo"));
            // FM27 shows both clubs in LoanTrialClub, each under a label ("Parent
            // Club", then "On loan at"), whichever way the loan goes; only the
            // names are links.
            if (Fm27 && FindNamed(header, "LoanTrialClub") is VisualElement loanAndTrial)
                loanClub = LinkTexts(loanAndTrial).LastOrDefault();
            if (!string.IsNullOrWhiteSpace(loanClub))
                profile.Club = loanClub;
            // A free agent's header has no PlayingTeam; its contract box says "Free Agent".
            if (string.IsNullOrWhiteSpace(profile.Club) &&
                FirstText(FindNamed(header, "Frame 1000003767")) is string contract && Prompts.NoClub(contract))
                profile.Club = contract.Trim();
            // FM27 says so where the club would be, in the player's language
            // (a player with a club has their league there instead): FM's
            // "Free Agent" text, the same ID in every language.
            if (Fm27 && string.IsNullOrWhiteSpace(profile.Club) && IsFreeAgent(header))
                profile.Club = "Free Agent";
            profile.Nationality = FirstText(FindNamed(header, "Frame 1000003766")) ?? CompactNation(header) ?? HeaderNation(header);
            profile.OtherNationalities = OtherNationalities(header, playerId);
            // FM27's compact header shows only the nation's code ("SCO"): its
            // name is bound as a staff member's is.
            if (Fm27)
            {
                WatchNation(header, playerId);
                if (NationById.TryGetValue(playerId, out string nationName))
                    profile.Nationality = nationName;
            }
            foreach (var value in TextValues(banner))
            {
                var match = AgePattern.Match(value);
                if (match.Success)
                {
                    profile.Age = int.Parse(match.Groups[1].Value);
                    break;
                }
            }
            if (profile.Age == 0)
                profile.Age = BoundAge(banner, out _);
            var attributes = FindNamed(root, "PlayerAttributesBlock");
            if (attributes == null || attributes.worldBound.width < 500)
                throw new InvalidOperationException(Text.T("The player Overview attribute panel is not visible."));
            var texts = TextValues(attributes);
            // FM27's Positions box, above the pitch, in every layout.
            if (Fm27 && string.IsNullOrWhiteSpace(profile.Position))
                profile.Position = ShortPosition(BoundText(attributes, Fm27ShortPositionPath));
            if (string.IsNullOrWhiteSpace(profile.Position))
                foreach (var value in texts)
                    if (PositionPattern.IsMatch(value))
                    {
                        profile.Position = value;
                        break;
                    }
            // In another language the compact header's abbreviations are kept as shown.
            if (string.IsNullOrWhiteSpace(profile.Position))
                profile.Position = FirstText(FindNamed(banner, "Frame 1000003800"));
            for (int i = 0; i + 1 < texts.Count; i++)
                if (IsLabel(texts[i], "Height", HeightLabel))
                {
                    profile.Height = texts[i + 1];
                    break;
                }
            int shown = 0, unknown = 0;
            List<(VisualElement Heading, string Section)> headings = null;
            foreach (var row in NamedElements(attributes, "attributes_row"))
            {
                if (row.worldBound.width < 40 || row.worldBound.height < 10)
                    continue;
                var values = TextValues(row);
                if (values.Count < 2)
                    continue;
                string stat = values[0];
                string score = values[values.Count - 1].Replace(" ", "");
                // "-" is not scouted yet; a range ("11-14") is known, if vaguely.
                bool hidden = score == "-" || score == "–";
                if (!stat.Contains("Rating") && (hidden || StatPattern.IsMatch(score)))
                {
                    shown++;
                    if (hidden)
                        unknown++;
                }
                if (!StatPattern.IsMatch(score))
                    continue;
                object number = score.Contains("-") || score.Contains("–") ? score : (object)int.Parse(score);
                // In another language, put into English (AttributeNames); a name
                // not known goes under its column's heading.
                if (!stat.Contains("Rating"))
                    AttributeNames.Add(profile, EnglishAttributes(), stat, number,
                                       () => AttributeSection(row, headings ??= AttributeHeadings(attributes)),
                                       warning => Instance?.Log.LogWarning(warning));
            }
            // No position anywhere (a layout not seen yet) doesn't stop the face:
            // a goalkeeper is told by their goalkeeping attributes.
            if (string.IsNullOrWhiteSpace(profile.Position) && !string.IsNullOrWhiteSpace(profile.Name))
            {
                profile.Position = profile.Goalkeeping.Count > 0 ? "Goalkeeper" : "footballer";
                Instance?.Log.LogWarning("No position found for " + profile.Name + "; described as a " + profile.Position +
                                         ". Player header, for diagnosis: " + DescribeTexts(header));
            }
            // Half or more not scouted is too little to describe them; otherwise the
            // known attributes are used.
            if (shown > 0 && unknown * 2 >= shown && !string.IsNullOrWhiteSpace(profile.Name))
                throw new NeedsScoutingException(profile.Name);
            if (string.IsNullOrWhiteSpace(profile.Name) || string.IsNullOrWhiteSpace(profile.Position) ||
                string.IsNullOrWhiteSpace(profile.Club) || string.IsNullOrWhiteSpace(profile.Nationality) ||
                string.IsNullOrWhiteSpace(profile.Height) || profile.Age < 14 ||
                profile.Technical.Count + profile.Mental.Count + profile.Goalkeeping.Count < 6)
            {
                if (diagnose)
                    Instance?.Log.LogWarning("Player header, for diagnosis: " + DescribeTexts(header));
                throw new InvalidOperationException("Incomplete profile (no API request): " +
                    "name=" + profile.Name + ", age=" + profile.Age + ", nationality=" + profile.Nationality +
                    ", position=" + profile.Position + ", club=" + profile.Club + ", height=" + profile.Height +
                    ", physical=" + profile.Physical.Count + ", technical=" + profile.Technical.Count +
                    ", mental=" + profile.Mental.Count + ", goalkeeping=" + profile.Goalkeeping.Count + ".");
            }
            profile.BiographyHeadline = CaptureBiographyHeadline(root);
            return profile;
        }

        // A player with half or more of their attributes hidden until they are
        // scouted: too few are known to describe them, which is said in a dialog
        // rather than as a failure.
        private sealed class ScoutingRetry
        {
            public long PersonId;
            public System.DateTime FirstUtc;
            public System.DateTime NextUtc;
            public Action Retry;
        }

        private ScoutingRetry _scoutingRetry;

        // Runs a pending Generate again while its profile is still the one shown.
        private void PollScoutingRetry()
        {
            var retry = _scoutingRetry;
            if (retry?.Retry == null || System.DateTime.UtcNow < retry.NextUtc)
                return;
            var again = retry.Retry;
            retry.Retry = null;
            var header = FindNamed(CurrentRoot(), "ReportHeader");
            if (header == null || !HeaderId(header, out long shown) || shown != retry.PersonId)
            {
                _scoutingRetry = null;
                return;
            }
            again();
        }

        private sealed class NeedsScoutingException : InvalidOperationException
        {
            public NeedsScoutingException(string name)
                : base(Text.T("Your scouts don't know enough about {0} yet: half or more of their attributes are unknown. Scout them first, and once most are known, RegenerateFM can make their face. No image was requested.", name)) { }
        }

        // FM26 shows a compact profile header on a smaller screen (1381 points
        // wide at 200% scaling, on Windows): its position is abbreviated ("M/AM
        // (C)") and its nation is in another box ("USA").
        private static readonly Dictionary<string, string> ShortPositions = new Dictionary<string, string>
        {
            ["GK"] = "Goalkeeper", ["D"] = "Defender", ["WB"] = "Wing-Back", ["DM"] = "Defensive Midfielder",
            ["M"] = "Midfielder", ["AM"] = "Attacking Midfielder", ["ST"] = "Striker",
        };

        private static readonly Dictionary<char, string> ShortSides = new Dictionary<char, string>
        {
            ['R'] = "Right", ['L'] = "Left", ['C'] = "Centre",
        };

        private static string CompactPosition(VisualElement banner)
        {
            foreach (var value in TextValues(FindNamed(banner, "Frame 1000003800")))
                if (ShortPositionPattern.IsMatch(value))
                    return ExpandPosition(value);
            return null;
        }

        // "M/AM (C)" as the full-size header writes it: "Midfielder (Centre), Attacking Midfielder (Centre)".
        private static string ExpandPosition(string value)
        {
            var parts = new List<string>();
            foreach (var group in value.Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries))
            {
                int open = group.IndexOf(" (", StringComparison.Ordinal);
                string roles = open < 0 ? group : group.Substring(0, open);
                string sides = open < 0 ? "" : string.Join(", ", group.Substring(open + 2).TrimEnd(')').Select(side => ShortSides[side]));
                foreach (var role in roles.Split('/'))
                    parts.Add(ShortPositions[role] + (sides.Length > 0 ? " (" + sides + ")" : ""));
            }
            return string.Join(", ", parts);
        }

        // The nation as the header's nation links show it, the longest of them:
        // a code by the age ("ENG") and the name in full ("England"). FM27's
        // frames have no numbered names to find the full one by.
        private static string HeaderNation(VisualElement header)
        {
            string nation = null;
            foreach (var link in NamedElements(header, "NationLink"))
            {
                var name = FirstText(link);
                if (!string.IsNullOrWhiteSpace(name) && (nation == null || name.Length > nation.Length))
                    nation = name;
            }
            return nation;
        }

        // FM27's text ID for "Free Agent" ("Libre de tout contrat", "Vereinslos"…)
        // where a player's club would be.
        private const int FreeAgentTextId = 25764;

        // Whether FM27's header says the player has no club: the text beside
        // the empty club is FM's "Free Agent" (by its ID, or its text in the
        // player's language), or, as FM27 27.0 showed it, there is no club
        // at all and only that text. The compact header hides that text, so
        // there it is found by its ID alone.
        private static bool IsFreeAgent(VisualElement header)
        {
            var check = FindNamed(header, "FreeAgentCheck");
            string shown = FirstText(check);
            if (shown == null)
            {
                // A compact header (a smaller window) may hide it while FM still
                // fills it in.
                if (HasLabelId(header, FreeAgentTextId))
                    return true;
                // FM27's smallest header (report-player-banner-min) has no such
                // text: it shows a player's club when there is one, and a free
                // agent's status badge ("FrA", "Lib.") where it isn't.
                return FindNamed(header, "report-player-banner-min") != null && FindNamed(header, "PlayingTeam") == null &&
                       FirstText(FindNamed(header, "StatusFlagsWidget")) != null;
            }
            if (WithLabelId(check, FreeAgentTextId) != null)
                return true;
            string freeAgent = GameText(FreeAgentTextId);
            if (freeAgent != null && string.Equals(shown.Trim(), freeAgent, StringComparison.OrdinalIgnoreCase))
                return true;
            if (FindNamed(header, "PlayingTeam") == null)
                return true;
            Instance?.Log.LogInfo("Not read as a free agent: the club is empty, and beside it is \"" + shown + "\" (FM's Free Agent is \"" +
                                  (freeAgent ?? "unknown") + "\")");
            return false;
        }

        // Whether any text under ``element``, shown or not, is FM's ``id``.
        private static bool HasLabelId(VisualElement element, int id)
        {
            if (element == null)
                return false;
            if (LabelId(element) == id)
                return true;
            for (int i = 0; i < element.hierarchy.childCount; i++)
                if (HasLabelId(element.hierarchy.ElementAt(i), id))
                    return true;
            return false;
        }

        // FM27's staff header has no numbered frames: its texts are the name, the
        // preferred job, the nation code and the age, then "Actions", the club
        // and the job at the club.
        private static void ReadFm27StaffHeader(VisualElement header, ProfileSnapshot profile)
        {
            var texts = TextValues(header);
            profile.Name = Fm27Name(header) ?? profile.Name;
            int actions = texts.FindIndex(value => IsLabel(value, "Actions", ActionsLabel));
            if (actions >= 0 && actions + 2 < texts.Count)
            {
                profile.Club ??= texts[actions + 1];
                profile.JobTitle = texts[actions + 2];
            }
            else if (string.IsNullOrWhiteSpace(profile.JobTitle) && texts.Count > 1)
                profile.JobTitle = texts[1];
        }

        private static string CompactNation(VisualElement header) =>
            FirstText(FindNamed(FindNamed(header, "Frame 1000003900"), "not-null"));

        private static ProfileSnapshot CaptureStaff(long personId, out VisualElement picture, out VisualElement root,
                                                    bool diagnose = true)
        {
            picture = null;
            root = CurrentRoot();
            if (root == null)
                throw new InvalidOperationException(Text.T("FM26 staff UI was not found."));
            var header = FindNamed(root, "ReportHeader");
            if (header == null || header.worldBound.width < 800 || IsPlayerOverview(root) || IsPlayerHeader(header))
                throw new InvalidOperationException(Text.T("Open a staff Overview before generating a face."));
            picture = FindNamed(header, "PersonPicture");
            var texts = TextValues(header);
            if (!HeaderId(header, out long visibleId) || visibleId != personId)
                throw new InvalidOperationException(Text.T("Staff profile changed; reopen it and try again."));
            var profile = new ProfileSnapshot { Type = "staff", Gender = HeaderGender(header, personId),
                                                Relatives = HeaderRelatives(header, personId) };
            var banner = FindNamed(header, "report-player-banner-max") ?? header;
            var bannerTexts = TextValues(banner);
            for (int i = 0; i < bannerTexts.Count; i++)
            {
                if (IdPattern.IsMatch(bannerTexts[i]))
                {
                    profile.Name = IdPattern.Replace(bannerTexts[i], "").Trim();
                    profile.Name = profile.Name.Trim(' ', '(', ')');
                    if (profile.Name.Length == 0 && i > 0)
                        profile.Name = bannerTexts[i - 1];
                    if (i + 1 < bannerTexts.Count)
                        profile.JobTitle = bannerTexts[i + 1];
                    break;
                }
            }
            // Without screen IDs the header has no "(ID:n)" text: the name is in
            // the same box as a player's, and the job title follows it.
            if (string.IsNullOrWhiteSpace(profile.Name))
            {
                foreach (var value in TextValues(FindNamed(banner, "Frame 1000003381")))
                    if (!IdPattern.IsMatch(value))
                    {
                        profile.Name = value;
                        break;
                    }
                int nameIndex = profile.Name == null ? -1 : bannerTexts.IndexOf(profile.Name);
                if (nameIndex >= 0 && nameIndex + 1 < bannerTexts.Count && string.IsNullOrWhiteSpace(profile.JobTitle))
                    profile.JobTitle = bannerTexts[nameIndex + 1];
            }
            profile.JobTitle = FirstText(FindNamed(banner, "Frame 1000003901")) ?? profile.JobTitle;
            // A staff header has no PlayingTeam: the club is the contract box's
            // first text (in the compact header, its ClubVisible text).
            var contract = FindNamed(header, "Frame 1000003767");
            var compact = FindNamed(header, "report-non-player-banner-min") is VisualElement min && min.worldBound.width > 0;
            var club = FirstText(FindNamed(contract, "ClubVisible"));
            profile.Club = FirstText(FindNamed(header, "PlayingTeam")) ?? club ?? (compact ? null : FirstText(contract));
            // The text under the name is the job ticked in Preferred Jobs (a Head
            // Performance Analyst can show Recruitment Analyst); the contract box
            // has the job at the club.
            profile.JobTitle = FirstText(FindNamed(contract, "Frame 1000003768")) ??
                               FirstText(FindNamed(contract, "Frame 1000003771")) ?? profile.JobTitle;
            if (Fm27)
                ReadFm27StaffHeader(header, profile);
            // Its nation is shown twice, as a code by the age ("ENG") and in full
            // ("England"); the compact header has only the code.
            foreach (var nation in NamedElements(header, "Frame 1000003766"))
            {
                var name = FirstText(nation);
                if (!string.IsNullOrWhiteSpace(name) && (profile.Nationality == null || name.Length > profile.Nationality.Length))
                    profile.Nationality = name;
            }
            if (compact)
                profile.Nationality ??= FirstText(FindNamed(header, "NationCell_12px--unpacked"));
            profile.Nationality ??= HeaderNation(header);
            WatchNation(header, personId);
            profile.OtherNationalities = OtherNationalities(header, personId);
            if (NationById.TryGetValue(personId, out string nationName))
                profile.Nationality = nationName;
            foreach (var value in bannerTexts)
            {
                var match = AgePattern.Match(value);
                if (match.Success)
                {
                    profile.Age = int.Parse(match.Groups[1].Value);
                    break;
                }
            }
            string ageText = null;
            if (profile.Age == 0)
                profile.Age = BoundAge(banner, out ageText);
            if (string.IsNullOrWhiteSpace(profile.Nationality) && !compact)
            {
                var ageIndex = bannerTexts.FindIndex(value => AgePattern.IsMatch(value) || value == ageText);
                if (ageIndex > 0)
                    profile.Nationality = bannerTexts[ageIndex - 1];
            }
            if (string.IsNullOrWhiteSpace(profile.Name) || string.IsNullOrWhiteSpace(profile.JobTitle) ||
                string.IsNullOrWhiteSpace(profile.Nationality) || profile.Age < 14 || profile.Age > 100 || picture == null ||
                // The compact header fills its boxes one by one: a club's staff
                // member waits for the club.
                compact && FindNamed(contract, "HasTeam") != null && profile.Club == null)
            {
                if (diagnose)
                    Instance?.Log.LogWarning("Staff header, for diagnosis: " + DescribeTexts(banner));
                throw new InvalidOperationException("Incomplete staff profile (no API request): name=" + profile.Name +
                    ", age=" + profile.Age + ", nationality=" + profile.Nationality + ", job=" + profile.JobTitle + ".");
            }
            profile.BiographyHeadline = CaptureBiographyHeadline(root);
            return profile;
        }

        // The UI document FM draws its screens in: FM26's, then FM27's.
        private static readonly string[] MainDocumentNames = { "PanelManager", "MainUIDocument" };

        // FM's main UIDocument, kept once found: finding it searches every
        // object Unity has loaded, which took 7-20 ms in FM27, and the checks
        // ask for it several times every half second.
        private static UIDocument _mainDocument;

        private static VisualElement CurrentRoot()
        {
            // Unity's == is also true once FM has destroyed the document.
            if (_mainDocument == null || _mainDocument.rootVisualElement == null)
            {
                _mainDocument = null;
                foreach (var document in Resources.FindObjectsOfTypeAll<UIDocument>())
                    if (Array.IndexOf(MainDocumentNames, document.name) >= 0 && document.rootVisualElement != null)
                    {
                        _mainDocument = document;
                        break;
                    }
            }
            return _mainDocument == null ? null : _mainDocument.rootVisualElement;
        }

        private static bool IsPlayerOverview(VisualElement root)
        {
            var attributes = FindNamed(root, "PlayerAttributesBlock");
            return attributes != null && attributes.worldBound.width > 500;
        }

        // What FM27's player header binds its position to, in the player's language:
        // in full ("Defender (Right, Centre), Wing-Back (Right)") in the standard
        // header, abbreviated ("D (RC), WB (R)") in the compact one FM27 shows in
        // a smaller window and in the attributes' Positions box.
        private const string Fm27PositionPath = "person.PositionCombinedStringLong";
        private const string Fm27ShortPositionPath = "person.PositionCombinedString";

        private static string Fm27Position(VisualElement header) =>
            BoundText(header, Fm27PositionPath) ?? ShortPosition(BoundText(header, Fm27ShortPositionPath));

        // English abbreviations written out, as the standard header has them;
        // another language's are kept as shown.
        private static string ShortPosition(string value) =>
            value != null && ShortPositionPattern.IsMatch(value) ? ExpandPosition(value) : value;

        // FM27's player and staff headers bind the name to person.Name. It isn't
        // always the banner's first text: while the header is redrawn (as a face
        // reloads) the name is briefly empty, and the first text is then a
        // player's squad number or a coach's job. Null until the name is there.
        private static string Fm27Name(VisualElement header) =>
            BoundText(FindNamed(header, "report-player-banner-max") ?? header, "person.Name");

        private static bool IsPlayerHeader(VisualElement header)
        {
            if (Fm27 && Fm27Position(header) != null)
                return true;
            foreach (var value in TextValues(header))
                if (PositionPattern.IsMatch(value))
                    return true;
            return false;
        }

        // The person a profile header shows. Its binding remapper maps "objectID"
        // to Person.UniqueId, the ID FM26 shows with "Show screen IDs in Title Bar",
        // so that preference isn't needed. Skins that print "(ID:n)" still work.
        private static bool HeaderId(VisualElement header, out long id)
        {
            if (BoundObjectId(header, out id) || TextId(TextValues(header), out id))
                return true;
            if (!Fm27 || !PersonNodeByMapping(header, out var bindings, out var person))
                return false;
            if (PersonUniqueId(person, out id))
                return true;
            // Nothing on screen binds it: bind it (as the gender is), and it is
            // there on a later read (a menu item reads the ID again on click).
            var personKey = person.Key;
            // By the node, not its Key (whose ToString is the same for every person).
            // FM27 reuses a freed node's memory for another person's node, so a
            // node bound a while ago whose ID still hasn't arrived is a new one:
            // it is bound again, or that profile would never be recognised.
            var pointer = ((Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase)person).Pointer;
            if (!UniqueIdBound.TryGetValue(pointer, out var boundAt) || System.DateTime.UtcNow - boundAt > UniqueIdRebind)
            {
                UniqueIdBound[pointer] = System.DateTime.UtcNow;
                try
                {
                    BindingPaths.Bind(bindings, personKey, "UniqueId", UniqueIdCallback);
                }
                catch (Exception error)
                {
                    Instance?.Log.LogWarning("The staff member's ID could not be bound: " + error.Message);
                }
            }
            return false;
        }

        private static bool BoundObjectId(VisualElement header, out long id)
        {
            id = 0;
            var remapper = ObjectIdRemapper(header);
            var view = BindableView(remapper);
            if (view == null || !GameSubsystems.TryGet<Bindings>(out var bindings) || bindings == null)
                return false;
            var key = view.Key;
            if (!bindings.TryGetNode(ref key, out var node) || node == null)
                return false;
            for (var child = node.FirstChild; child != null; child = child.NextSibling)
                if (child.Name == "objectID")
                {
                    var value = child.Value;
                    return value != null && !value.IsNull && long.TryParse(value.AsString(), out id) && id > 0;
                }
            return false;
        }

        // FM27's staff header has no objectID mapping; one of its remappers maps
        // a name to a property of "person" ({nation -> person.nation}), whose
        // alias's parent is the Person node. Its UniqueId is the person's ID.
        private static bool PersonNodeByMapping(VisualElement header, out Bindings bindings, out IReadOnlyNode person)
        {
            person = null;
            bindings = null;
            if (header == null || !GameSubsystems.TryGet<Bindings>(out bindings) || bindings == null)
                return false;
            foreach (var element in AllElements(header))
            {
                var remapper = element.TryCast<BindingRemapper>();
                if (remapper?.Mappings == null)
                    continue;
                foreach (var mapping in remapper.Mappings)
                {
                    if (!(mapping.to ?? "").StartsWith("person.", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var view = BindableView(remapper);
                    if (view == null)
                        break;
                    var key = view.Key;
                    if (!bindings.TryGetNode(ref key, out var node) || node == null)
                        break;
                    // The node's children are capitalised ("Nation" for the mapping's "nation").
                    for (var child = node.FirstChild; child != null; child = child.NextSibling)
                    {
                        if (string.Equals(child.Name, mapping.from, StringComparison.OrdinalIgnoreCase))
                        {
                            var alias = child.Alias;
                            if (bindings.TryGetNode(ref alias, out var target) && target?.Parent != null)
                            {
                                person = target.Parent;
                                return true;
                            }
                        }
                    }
                }
            }
            return false;
        }

        // When each person node's UniqueId was bound. Its value arrives a frame or
        // so later; one still missing after UniqueIdRebind is on a reused node.
        private static readonly Dictionary<IntPtr, System.DateTime> UniqueIdBound = new Dictionary<IntPtr, System.DateTime>();
        private static readonly TimeSpan UniqueIdRebind = TimeSpan.FromSeconds(2);
        private static readonly Bindings.ValueChangedCallback UniqueIdCallback =
            new Action<Bindings.Key, SI.Core.TypedValue>((_, _) => { });

        private static bool PersonUniqueId(IReadOnlyNode person, out long id)
        {
            id = 0;
            for (var child = person?.FirstChild; child != null; child = child.NextSibling)
                if (string.Equals(child.Name, "UniqueId", StringComparison.OrdinalIgnoreCase))
                {
                    var value = child.Value;
                    return value != null && !value.IsNull && long.TryParse(value.AsString(), out id) && id > 0;
                }
            return false;
        }

        private static IEnumerable<VisualElement> AllElements(VisualElement element)
        {
            if (element == null)
                yield break;
            yield return element;
            for (int i = 0; i < element.hierarchy.childCount; i++)
                foreach (var child in AllElements(element.hierarchy.ElementAt(i)))
                    yield return child;
        }

        // FM26 binds a person's gender as Person.IsPersonFemale. The header's
        // objectID aliases Person.UniqueId, so the Person node is that alias's
        // parent. Bound values arrive a frame or more after the bind, so the
        // answer is kept by person ID, and the header is bound when it appears.
        private static readonly Dictionary<long, bool> FemaleById = new Dictionary<long, bool>();
        private static readonly Dictionary<long, Bindings.ValueChangedCallback> GenderCallbacks =
            new Dictionary<long, Bindings.ValueChangedCallback>();
        private const string GenderProperty = "IsPersonFemale";

        private void CheckGender()
        {
            var root = CurrentRoot();
            var header = root == null ? null : FindNamed(root, "ReportHeader");
            // FM27's staff header has no objectID; HeaderId finds its person.
            if (header != null && (BoundObjectId(header, out long id) || Fm27 && HeaderId(header, out id)))
            {
                WatchGender(header, id);
                WatchNation(header, id);
                WatchOtherNations(header, id);
                if (Fm27Position(header) != null)
                    WatchPosition(header, id);
                WatchFavoured(header, id);
                WatchNewgenLook(header, id);
            }
        }

        private static string HeaderGender(VisualElement header, long id)
        {
            WatchGender(header, id);
            return FemaleById.TryGetValue(id, out bool female) ? (female ? "female" : "male") : null;
        }

        private static void WatchGender(VisualElement header, long id)
        {
            if (FemaleById.ContainsKey(id) || !PersonNodeKey(header, out var bindings, out var personKey))
                return;
            if (BindingPaths.Exists(bindings, personKey, GenderProperty))
            {
                var value = BindingPaths.Get(bindings, personKey, GenderProperty);
                if (value != null && !value.IsNull && bool.TryParse(value.AsString(), out bool known))
                {
                    FemaleById[id] = known;
                    Instance?.Log.LogInfo($"Person {id} is {(known ? "female" : "male")}");
                    return;
                }
            }
            if (GenderCallbacks.ContainsKey(id))
                return;
            Bindings.ValueChangedCallback callback = null;
            callback = new Action<Bindings.Key, SI.Core.TypedValue>((key, value) =>
            {
                if (value == null || value.IsNull || !bool.TryParse(value.AsString(), out bool female))
                    return;
                FemaleById[id] = female;
                Instance?.Log.LogInfo($"Person {id} is {(female ? "female" : "male")}");
                // One answer is enough; drop the binding so viewed people don't pile up.
                if (GenderCallbacks.Remove(id) && GameSubsystems.TryGet<Bindings>(out var current) && current != null)
                {
                    var unbindKey = key;
                    try { current.Unbind(ref unbindKey, callback); }
                    catch (Exception) { }
                }
            });
            GenderCallbacks[id] = callback;
            BindingPaths.Bind(bindings, personKey, GenderProperty, callback);
        }

        // FM27's staff header shows only the nation's code ("CHI", Chile), so
        // its name is bound as a player's header binds it, Person.Nation.Name,
        // and kept by person ID as the gender is.
        private static readonly Dictionary<long, string> NationById = new Dictionary<long, string>();
        private static readonly Dictionary<long, Bindings.ValueChangedCallback> NationCallbacks =
            new Dictionary<long, Bindings.ValueChangedCallback>();
        private const string NationNameProperty = "Nation.Name";

        private static void WatchNation(VisualElement header, long id) =>
            WatchPersonText(header, id, NationNameProperty, NationById, NationCallbacks);

        // A person's nationalities beyond their first, which no header shows.
        // FM27 binds them all as NationalitiesText ("German, English,
        // Nigerian", the first being the person's own nationality), in the
        // game's language; Person.SecondNationality is a number, 0 or less
        // for someone with no other. SecondNationalityReference.Name, the
        // second's name, stands in if NationalitiesText doesn't come (FM26
        // hasn't been checked for it), and also when the list gives no other
        // nationality but the number says there is one: a language that joins
        // the list with a word ("Anglais et Nigérian") would otherwise lose
        // the second nationality. Kept by person ID, as the gender is: the
        // final answer in OtherNationsById (empty for none), the stand-in in
        // SecondNationById until then.
        private static readonly Dictionary<long, string[]> OtherNationsById = new Dictionary<long, string[]>();
        private static readonly Dictionary<long, string> SecondNationById = new Dictionary<long, string>();
        private static readonly HashSet<long> OtherNationsWatched = new HashSet<long>();
        private const string SecondNationNumberProperty = "SecondNationality";
        private const string SecondNationNameProperty = "SecondNationalityReference.Name";
        private const string NationalitiesTextProperty = "NationalitiesText";

        private static void WatchOtherNations(VisualElement header, long id)
        {
            if (OtherNationsById.ContainsKey(id) || OtherNationsWatched.Contains(id) ||
                !PersonNodeKey(header, out var bindings, out var personKey))
                return;
            OtherNationsWatched.Add(id);
            var bound = new List<(Bindings.Key Key, Bindings.ValueChangedCallback Callback)>();
            bool done = false;
            // The list as FM gave it, when it named no other nationality, and
            // whether the number says there is one: together they wait for
            // the second nationality's name.
            string emptyList = null;
            bool hasSecond = false;
            // One answer is enough; drop the bindings so viewed people don't pile up.
            void Release()
            {
                if (!GameSubsystems.TryGet<Bindings>(out var current) || current == null)
                    return;
                foreach (var (key, callback) in bound)
                {
                    var unbindKey = key;
                    try { current.Unbind(ref unbindKey, callback); }
                    catch (Exception) { }
                }
                bound.Clear();
            }
            void Answer(string[] nations, string list)
            {
                if (done)
                    return;
                done = true;
                OtherNationsById[id] = nations;
                OtherNationsWatched.Remove(id);
                Instance?.Log.LogInfo("Person " + id + (nations.Length == 0 ? " has no other nationality"
                    : "'s other nationalities: " + string.Join(", ", nations)) +
                    (list != null ? " (listed as \"" + list + "\")" : ""));
                Release();
            }
            // The list named none, but there is a second nationality: its name.
            void SecondFromItsName()
            {
                if (emptyList != null && hasSecond && SecondNationById.TryGetValue(id, out string second))
                    Answer(new[] { second }, emptyList);
            }
            Bindings.ValueChangedCallback number = new Action<Bindings.Key, SI.Core.TypedValue>((key, value) =>
            {
                if (value == null || value.IsNull)
                    Answer(new string[0], emptyList);
                else if (int.TryParse(value.AsString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int nation))
                {
                    if (nation <= 0)
                        Answer(new string[0], emptyList);
                    else
                    {
                        hasSecond = true;
                        SecondFromItsName();
                    }
                }
            });
            Bindings.ValueChangedCallback all = new Action<Bindings.Key, SI.Core.TypedValue>((key, value) =>
            {
                string text = value == null || value.IsNull ? null : LinkedText(value.AsString())?.Trim();
                if (string.IsNullOrEmpty(text))
                    return;
                string[] others = Prompts.OtherNationsFromList(text);
                if (others.Length > 0)
                    Answer(others, text);
                else
                {
                    emptyList = text;
                    SecondFromItsName();
                }
            });
            Bindings.ValueChangedCallback name = new Action<Bindings.Key, SI.Core.TypedValue>((key, value) =>
            {
                string text = value == null || value.IsNull ? null : LinkedText(value.AsString())?.Trim();
                if (string.IsNullOrEmpty(text))
                    return;
                SecondNationById[id] = text;
                SecondFromItsName();
            });
            bound.Add((BindingPaths.Bind(bindings, personKey, NationalitiesTextProperty, all), all));
            bound.Add((BindingPaths.Bind(bindings, personKey, SecondNationNumberProperty, number), number));
            bound.Add((BindingPaths.Bind(bindings, personKey, SecondNationNameProperty, name), name));
            // An answer while binding came before all of them could be dropped.
            if (done)
                Release();
        }

        // The other nationalities for the prompt: NationalitiesText's, or the
        // second nationality's name until that comes; null when there are
        // none or nothing has arrived yet.
        private static string[] OtherNationalities(VisualElement header, long id)
        {
            WatchOtherNations(header, id);
            if (OtherNationsById.TryGetValue(id, out var nations))
                return nations.Length > 0 ? nations : null;
            return SecondNationById.TryGetValue(id, out string second) ? new[] { second } : null;
        }

        // A player's positions in full, as FM27's standard header binds them
        // (person.PositionCombinedStringLong), for the compact header that
        // shows them abbreviated.
        private static readonly Dictionary<long, string> PositionById = new Dictionary<long, string>();
        private static readonly Dictionary<long, Bindings.ValueChangedCallback> PositionCallbacks =
            new Dictionary<long, Bindings.ValueChangedCallback>();
        private const string PositionProperty = "PositionCombinedStringLong";

        private static void WatchPosition(VisualElement header, long id) =>
            WatchPersonText(header, id, PositionProperty, PositionById, PositionCallbacks);

        // Binds the person's property and keeps its shown text by person ID;
        // once it has arrived, the binding is dropped.
        private static void WatchPersonText(VisualElement header, long id, string property, Dictionary<long, string> texts,
                                            Dictionary<long, Bindings.ValueChangedCallback> callbacks)
        {
            if (!Fm27 || texts.ContainsKey(id) || callbacks.ContainsKey(id) ||
                !PersonNodeKey(header, out var bindings, out var personKey))
                return;
            Bindings.ValueChangedCallback callback = null;
            callback = new Action<Bindings.Key, SI.Core.TypedValue>((key, value) =>
            {
                string text = value == null || value.IsNull ? null : LinkedText(value.AsString())?.Trim();
                if (string.IsNullOrEmpty(text))
                    return;
                texts[id] = text;
                if (callbacks.Remove(id) && GameSubsystems.TryGet<Bindings>(out var current) && current != null)
                {
                    var unbindKey = key;
                    try { current.Unbind(ref unbindKey, callback); }
                    catch (Exception) { }
                }
            });
            callbacks[id] = callback;
            BindingPaths.Bind(bindings, personKey, property, callback);
        }

        // A linked name as FM27 binds it, "\u0001<link data>\u0002Chile\u0001":
        // its shown text. Other text is returned as it is.
        private static readonly Regex Link = new Regex("\u0001[^\u0002\u0001]*\u0002([^\u0001]*)\u0001", RegexOptions.Compiled);

        private static string LinkedText(string value) => value == null ? null : Link.Replace(value, "$1");

        // A nation's code as FM27's compact headers show it ("ENG"), rather than its name.
        private static bool IsNationCode(string nation) =>
            nation != null && nation.Length <= 3 && nation.All(char.IsUpper);

        private static bool PersonNodeKey(VisualElement header, out Bindings bindings, out Bindings.Key personKey)
        {
            personKey = default;
            bindings = null;
            var view = BindableView(ObjectIdRemapper(header));
            if (view == null && Fm27 && PersonNodeByMapping(header, out bindings, out var person))
            {
                personKey = person.Key;
                return true;
            }
            if (view == null || !GameSubsystems.TryGet<Bindings>(out bindings) || bindings == null)
                return false;
            var key = view.Key;
            if (!bindings.TryGetNode(ref key, out var node) || node == null)
                return false;
            for (var child = node.FirstChild; child != null; child = child.NextSibling)
                if (child.Name == "objectID")
                {
                    var alias = child.Alias;
                    if (!bindings.TryGetNode(ref alias, out var target) || target?.Parent == null)
                        return false;
                    personKey = target.Parent.Key;
                    return true;
                }
            return false;
        }

        // FM26 lists a person's family under Person.FavouredPeople, with
        // team-mates and former coaches: a list of groups, each a DisplayString
        // ("Brothers", "Father") and a PersonList. Each group, and then each
        // person, is copied into a node of RegenerateFM's own so that its
        // properties can be bound, as FM26's own lists do. Only the person on
        // screen keeps those nodes and bindings; a person whose list was still
        // arriving when another opened is read again next time.
        private static readonly Dictionary<long, List<(string Relation, string PersonId)>> FavouredById =
            new Dictionary<long, List<(string Relation, string PersonId)>>();
        private static readonly List<(Bindings.Key Root, string Path, Bindings.ValueChangedCallback Callback)> FavouredBindings =
            new List<(Bindings.Key, string, Bindings.ValueChangedCallback)>();
        private static readonly List<Bindings.Key> FavouredProbes = new List<Bindings.Key>();
        private static long _favouredId;
        private static int _favouredPending;
        private static int _probeSerial;

        private static string FamilyText(ProfileSnapshot profile)
        {
            try
            {
                var family = Prompts.FamilyRelatives(profile);
                return family.Count == 0 ? null : string.Join(", ", family.Select(item => item.Relation + " " + item.PersonId));
            }
            catch (ArgumentException error) { return error.Message; }
        }

        private static List<(string Relation, string PersonId)> HeaderRelatives(VisualElement header, long id)
        {
            WatchFavoured(header, id);
            return FavouredById.TryGetValue(id, out var found) && !(id == _favouredId && _favouredPending > 0)
                ? new List<(string Relation, string PersonId)>(found) : new List<(string Relation, string PersonId)>();
        }

        private static void WatchFavoured(VisualElement header, long id)
        {
            if (id == _favouredId || !PersonNodeKey(header, out var bindings, out var personKey))
                return;
            ReleaseFavoured(bindings);
            if (FavouredById.ContainsKey(id))
                return;
            _favouredId = id;
            var found = FavouredById[id] = new List<(string Relation, string PersonId)>();
            BindValue(bindings, personKey, "FavouredPeople.FavouredPeopleReasonList", groups =>
            {
                var list = groups.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<SI.Core.TypedValue>>();
                for (int i = 0; list != null && i < list.Count; i++)
                {
                    var group = Probe(bindings, list[i]);
                    BindValue(bindings, group, "DisplayString", display =>
                    {
                        string relation = display.AsString();
                        BindValue(bindings, group, "PersonList", people =>
                        {
                            var members = people.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<SI.Core.TypedValue>>();
                            for (int j = 0; members != null && j < members.Count; j++)
                                BindValue(bindings, Probe(bindings, members[j]), "UniqueId", unique =>
                                {
                                    if (long.TryParse(unique.AsString(), out long other) && other > 0 &&
                                        !found.Contains((relation, other.ToString())))
                                        found.Add((relation, other.ToString()));
                                });
                        });
                    });
                }
            });
        }

        // Drops the nodes and bindings made for the last person; their list is
        // forgotten if it hadn't all arrived.
        private static void ReleaseFavoured(Bindings bindings)
        {
            if (_favouredPending > 0)
                FavouredById.Remove(_favouredId);
            foreach (var (root, path, callback) in FavouredBindings)
            {
                try { BindingPaths.Unbind(bindings, root, path, callback); }
                catch (Exception) { }
            }
            foreach (var probe in FavouredProbes)
            {
                var key = probe;
                try { bindings.Remove(ref key); }
                catch (Exception) { }
            }
            FavouredBindings.Clear();
            FavouredProbes.Clear();
            _favouredId = 0;
            _favouredPending = 0;
        }

        // A node of RegenerateFM's own holding ``value``, so its properties can be bound.
        private static Bindings.Key Probe(Bindings bindings, SI.Core.TypedValue value)
        {
            var key = BindingPaths.Set(bindings, "RegenerateFMFavoured" + (++_probeSerial), value);
            FavouredProbes.Add(key);
            return key;
        }

        // Binds root's path; got runs once, with the first value FM26 sends.
        private static void BindValue(Bindings bindings, Bindings.Key root, string path, Action<SI.Core.TypedValue> got)
        {
            bool answered = false;
            Bindings.ValueChangedCallback callback = new Action<Bindings.Key, SI.Core.TypedValue>((key, value) =>
            {
                if (answered || value == null || value.IsNull)
                    return;
                answered = true;
                _favouredPending--;
                try { got(value); }
                catch (Exception error) { Instance?.Log.LogWarning("Reading " + path + " failed: " + error.Message); }
            });
            _favouredPending++;
            FavouredBindings.Add((root, path, callback));
            BindingPaths.Bind(bindings, root, path, callback);
        }

        // Bindings' methods that take a path. Il2CppInterop's wrappers pass a
        // ref ReadOnlySpan<char> as the boxed span rather than its contents. Under
        // Proton with BepInEx be.760, FM26 then hashed an empty path (HashPath gave
        // the empty string's hash) and answered for the Person node itself, so
        // IsPersonFemale and FavouredPeople never arrived. These pass the span's
        // contents, which is what FM26's code expects.
        private static class BindingPaths
        {
            // The first of these generated method fields the game's Bindings has.
            private static IntPtr Method(params string[] names)
            {
                foreach (string name in names)
                {
                    var field = typeof(Bindings).GetField("NativeMethodInfoPtr_" + name,
                                                          System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    if (field != null)
                        return (IntPtr)field.GetValue(null);
                }
                throw new MissingFieldException(nameof(Bindings), names[0]);
            }

            private static readonly IntPtr ExistsMethod = Method("Exists_Public_Boolean_byref_Key_byref_ReadOnlySpan_1_Char_0");
            private static readonly IntPtr GetMethod = Method("Get_Public_TypedValue_byref_Key_byref_ReadOnlySpan_1_Char_0");
            // FM27's Bind takes an owner before the callback, which it records, so
            // it can't be null: one object, kept for the plugin's life.
            private static readonly Il2CppSystem.Object BindOwner = new Il2CppSystem.Object();
            private static readonly bool BindTakesObject = !Fm26BindMethodExists();
            private static readonly IntPtr BindMethod = Method("Bind_Public_Key_byref_Key_byref_ReadOnlySpan_1_Char_ValueChangedCallback_0",
                                                               "Bind_Public_Key_byref_Key_byref_ReadOnlySpan_1_Char_Object_ValueChangedCallback_0");

            private static bool Fm26BindMethodExists() =>
                typeof(Bindings).GetField("NativeMethodInfoPtr_Bind_Public_Key_byref_Key_byref_ReadOnlySpan_1_Char_ValueChangedCallback_0",
                                          System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static) != null;
            private static readonly IntPtr UnbindMethod = Method("Unbind_Public_Void_byref_Key_byref_ReadOnlySpan_1_Char_ValueChangedCallback_0");
            private static readonly IntPtr SetMethod = Method("Set_Public_Key_byref_ReadOnlySpan_1_Char_TypedValue_NodeFlags_SetFlags_0");

            // Calls method with the span's contents (and the root key, if any)
            // before the other arguments.
            private static unsafe IntPtr Invoke(IntPtr method, Bindings bindings, Bindings.Key* root, string path,
                                                params IntPtr[] rest)
            {
                Il2CppSystem.String text = path;
                var span = Il2CppSystem.MemoryExtensions.AsSpan(text);
                int count = (root != null ? 1 : 0) + 1 + rest.Length;
                IntPtr* args = stackalloc IntPtr[count];
                int next = 0;
                if (root != null)
                    args[next++] = (IntPtr)root;
                args[next++] = IL2CPP.il2cpp_object_unbox(IL2CPP.Il2CppObjectBaseToPtrNotNull(span));
                foreach (var arg in rest)
                    args[next++] = arg;
                IntPtr error = IntPtr.Zero;
                IntPtr result = IL2CPP.il2cpp_runtime_invoke(method, IL2CPP.Il2CppObjectBaseToPtrNotNull(bindings), (void**)args, ref error);
                GC.KeepAlive(text);
                GC.KeepAlive(span);
                Il2CppInterop.Runtime.Il2CppException.RaiseExceptionIfNecessary(error);
                return result;
            }

            public static unsafe bool Exists(Bindings bindings, Bindings.Key root, string path) =>
                *(bool*)IL2CPP.il2cpp_object_unbox(Invoke(ExistsMethod, bindings, &root, path));

            public static unsafe SI.Core.TypedValue Get(Bindings bindings, Bindings.Key root, string path)
            {
                IntPtr value = Invoke(GetMethod, bindings, &root, path);
                return value == IntPtr.Zero ? null : Il2CppInterop.Runtime.Runtime.Il2CppObjectPool.Get<SI.Core.TypedValue>(value);
            }

            public static unsafe Bindings.Key Bind(Bindings bindings, Bindings.Key root, string path, Bindings.ValueChangedCallback callback)
            {
                var key = *(Bindings.Key*)IL2CPP.il2cpp_object_unbox(
                    BindTakesObject ? Invoke(BindMethod, bindings, &root, path, IL2CPP.Il2CppObjectBaseToPtrNotNull(BindOwner), IL2CPP.Il2CppObjectBaseToPtr(callback))
                                    : Invoke(BindMethod, bindings, &root, path, IL2CPP.Il2CppObjectBaseToPtr(callback)));
                GC.KeepAlive(callback);
                return key;
            }

            public static unsafe void Unbind(Bindings bindings, Bindings.Key root, string path, Bindings.ValueChangedCallback callback)
            {
                Invoke(UnbindMethod, bindings, &root, path, IL2CPP.Il2CppObjectBaseToPtr(callback));
                GC.KeepAlive(callback);
            }

            // A node at path from the root, holding value.
            public static unsafe Bindings.Key Set(Bindings bindings, string path, SI.Core.TypedValue value)
            {
                byte flags = 0;
                int setFlags = 0;
                var key = *(Bindings.Key*)IL2CPP.il2cpp_object_unbox(
                    Invoke(SetMethod, bindings, null, path, IL2CPP.Il2CppObjectBaseToPtr(value), (IntPtr)(&flags), (IntPtr)(&setFlags)));
                GC.KeepAlive(value);
                return key;
            }
        }

        // An element's bindable view: IBindableElement's in FM26; in FM27 GetView
        // is IBindableComponent's, which FM26's interop assemblies (that this is
        // built against) don't have, so it is found by name in the game's.
        private static IView BindableView(BindingRemapper element)
        {
            if (element == null)
                return null;
            if (!Fm27)
                return Fm26BindableView(element);
            if (_bindableComponentGetView == null)
            {
                var component = typeof(IBindableElement).Assembly.GetType("SI.Bindable.IBindableComponent", true);
                _bindableComponentTryCast = typeof(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase).GetMethod("TryCast").MakeGenericMethod(component);
                _bindableComponentGetView = component.GetMethod("GetView", Type.EmptyTypes);
            }
            var bindable = _bindableComponentTryCast.Invoke(element, null);
            return bindable == null ? null : (IView)_bindableComponentGetView.Invoke(bindable, null);
        }

        private static System.Reflection.MethodInfo _bindableComponentTryCast, _bindableComponentGetView;

        // Only compiled on FM26: FM27's IBindableElement has no GetView.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static IView Fm26BindableView(BindingRemapper element) => element.TryCast<IBindableElement>()?.GetView();

        private static BindingRemapper ObjectIdRemapper(VisualElement element)
        {
            if (element == null)
                return null;
            var remapper = element.TryCast<BindingRemapper>();
            if (remapper?.Mappings != null)
                foreach (var mapping in remapper.Mappings)
                    if (mapping.from == "objectID" && (mapping.to ?? "").EndsWith(".UniqueId", StringComparison.OrdinalIgnoreCase))
                        return remapper;
            for (int i = 0; i < element.hierarchy.childCount; i++)
            {
                var found = ObjectIdRemapper(element.hierarchy.ElementAt(i));
                if (found != null)
                    return found;
            }
            return null;
        }

        private static bool TextId(List<string> values, out long id)
        {
            foreach (var value in values)
            {
                var match = IdPattern.Match(value);
                if (match.Success && long.TryParse(match.Groups[1].Value, out id))
                    return true;
            }
            id = 0;
            return false;
        }

        private static string CaptureBiographyHeadline(VisualElement root)
        {
            foreach (var section in NamedElements(root, "Biography"))
            {
                var values = TextValues(section);
                foreach (var value in values)
                    if (!value.Equals("Biography", StringComparison.OrdinalIgnoreCase) && value.Length >= 35)
                        return FirstParagraph(value);
            }
            var visible = TextValues(root);
            for (int i = 0; i < visible.Count; i++)
                if (visible[i].Equals("Biography", StringComparison.OrdinalIgnoreCase))
                    for (int j = i + 1; j < Math.Min(i + 8, visible.Count); j++)
                    {
                        if (visible[j].Length >= 35 && visible[j].Contains(" "))
                            return FirstParagraph(visible[j]);
                        if (visible[j].Equals("Staff History", StringComparison.OrdinalIgnoreCase))
                            break;
                    }
            return null;
        }

        private static string FirstParagraph(string text)
        {
            var paragraph = Regex.Split(text.Trim(), @"\r?\n\s*\r?\n")[0].Trim();
            return paragraph.Length <= 600 ? paragraph : paragraph.Substring(0, 600).TrimEnd();
        }

        // Each frame's checks, from StaffWatcher's Update.
        private float _nextScan;
        private string _lastFrameError;

        private void RunFrame()
        {
            try
            {
                Frame();
            }
            catch (Exception error)
            {
                // Unity's log may not reach BepInEx's (FM27's doesn't), so each new failure is logged here.
                string text = error.ToString();
                if (text != _lastFrameError)
                    Log.LogError("RegenerateFM's per-frame checks failed: " + text);
                _lastFrameError = text;
            }
        }

        private void Frame()
        {
            CheckRefreshTimeout();
            RefillEmptyContent();
            PollGeneration();
            PollKeyCheck();
            PollCreditsSignIn();
            PollKeyBalance();
            PollKeyTyping();
            PollCreditsNotice();
            try { PollSquadBalance(); }
            catch (Exception error) { Log.LogWarning("Credits check failed: " + error); CancelSquadScan(); }
            try { ReadMatchEthnicities(); }
            catch (Exception error) { Log.LogWarning("Match appearance scan failed: " + error.Message); }
            try { PollScoutingRetry(); }
            catch (Exception error) { Log.LogWarning("Profile check failed: " + error.Message); }
            if (Time.unscaledTime < _nextScan)
                return;
            _nextScan = Time.unscaledTime + 0.5f;
            SyncLanguage();
            try { CheckUiDumpFlag(); }
            catch (Exception error) { Log.LogWarning("UI dump failed: " + error.Message); }
            try { CheckGender(); }
            catch (Exception error) { Log.LogWarning("Gender scan failed: " + error.Message); }
            try { CheckBiographyCache(); }
            catch (Exception error) { Log.LogWarning("Biography scan failed: " + error.Message); }
            try { CheckPortraitTrigger(); }
            catch (Exception error) { Log.LogWarning("Portrait menu setup failed: " + error.Message); }
            try { RestoreFaceStatus(); }
            catch (Exception error) { Log.LogWarning("Face status check failed: " + error.Message); }
            try { CheckUpdateNotice(); }
            catch (Exception error) { Log.LogWarning("Update notice failed: " + error.Message); }
            try { CheckFaceOwners(); }
            catch (Exception error) { Log.LogWarning("Face owner check failed: " + error.Message); }
            try { CheckDialogPage(); }
            catch (Exception error) { Log.LogWarning("Dialog check failed: " + error.Message); }
            try { CheckSquadMenu(); CheckStaffMenu(); PollSquadScan(); }
            catch (Exception error) { Log.LogWarning("Squad scan failed: " + error); CancelSquadScan(); }
            try { PollSquadBatch(); }
            catch (Exception error) { StopSquadBatch(Text.T("Squad generation stopped: {0}", error.Message)); }
            try { CheckAgedFacesOffer(); }
            catch (Exception error) { Log.LogWarning("Aged faces offer failed: " + error.Message); }
        }

        public sealed class StaffWatcher : MonoBehaviour
        {
            public StaffWatcher(IntPtr pointer) : base(pointer) { }

            private void Update() => Instance?.RunFrame();
        }
    }
}
