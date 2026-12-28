using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace RegenerateFM.Tests
{
    // The prompts and appearance traits for a range of profiles, exactly as
    // Fixtures/expected-prompts.json has them.
    public class PromptTests
    {
        private static readonly JsonDocument Fixtures =
            JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "expected-prompts.json")));

        public static ProfileSnapshot Profile(JsonElement json)
        {
            string Text(string name) =>
                json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            string[] Texts(string name) =>
                json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
                    ? value.EnumerateArray().Select(item => item.GetString()).ToArray() : null;
            Dictionary<string, object> Stats(string name)
            {
                var stats = new Dictionary<string, object>();
                if (json.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Object)
                    foreach (var stat in values.EnumerateObject())
                        stats[stat.Name] = stat.Value.ValueKind == JsonValueKind.Number ? stat.Value.GetInt32() : stat.Value.GetString();
                return stats;
            }
            var profile = new ProfileSnapshot
            {
                Type = Text("type") ?? "player", Name = Text("name"), Nationality = Text("nationality"),
                OtherNationalities = Texts("otherNationalities"), JobTitle = Text("jobTitle"),
                Position = Text("position"), Club = Text("club"), Height = Text("height"), BiographyHeadline = Text("biographyHeadline"),
                Gender = Text("gender"), Ethnicity = Text("ethnicity"), SkinTone = Text("skinTone"), HairColour = Text("hairColour"),
                Likeness = json.TryGetProperty("likeness", out var likeness) && likeness.ValueKind == JsonValueKind.True,
                Age = json.TryGetProperty("age", out var age) ? age.GetInt32() : 0,
                Physical = Stats("physical"), Technical = Stats("technical"), Mental = Stats("mental"), Goalkeeping = Stats("goalkeeping"),
            };
            if (json.TryGetProperty("relatives", out var relatives))
                foreach (var relative in relatives.EnumerateArray())
                    profile.Relatives.Add((relative.GetProperty("relation").GetString(), relative.GetProperty("personId").GetString()));
            return profile;
        }

        private static string Optional(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        [Fact]
        public void PromptsMatchTheExpectedOnes()
        {
            int checkedCases = 0;
            foreach (var item in Fixtures.RootElement.GetProperty("cases").EnumerateArray())
            {
                string action = item.GetProperty("action").GetString();
                var profile = Profile(item.GetProperty("profile"));
                string personId = Optional(item, "personId");
                string prompt = null, error = null;
                try
                {
                    prompt = action switch
                    {
                        "update" => Prompts.UpdatePrompt(profile),
                        "newgen" => Prompts.NewgenPrompt(profile, personId, null),
                        "relative" => Prompts.RelativePrompt(profile, Optional(item, "relation"), personId, null),
                        _ => Prompts.ProfilePrompt(profile, personId, null),
                    };
                }
                catch (ArgumentException exception)
                {
                    error = exception.Message;
                }
                Assert.Equal(Optional(item, "error"), error);
                Assert.Equal(Optional(item, "prompt"), prompt);
                checkedCases++;
            }
            Assert.Equal(186, checkedCases);
        }

        [Fact]
        public void AppearanceTraitsMatchTheExpectedOnes()
        {
            foreach (var item in Fixtures.RootElement.GetProperty("traits").EnumerateArray())
            {
                var profile = new ProfileSnapshot { Ethnicity = Optional(item, "ethnicity"), Type = Optional(item, "type") ?? "player" };
                if (item.TryGetProperty("attributes", out var attributes))
                    foreach (var attribute in attributes.EnumerateObject())
                        profile.Mental[attribute.Name] = attribute.Value.ValueKind == JsonValueKind.Number
                            ? attribute.Value.GetInt32() : (object)attribute.Value.GetString();
                var traits = Appearance.AppearanceTraits(item.GetProperty("seed").GetString(), item.GetProperty("age").GetInt32(),
                                                         Optional(item, "gender"), Optional(item, "family"), profile);
                var expected = item.GetProperty("traits").EnumerateObject().ToDictionary(trait => trait.Name, trait => trait.Value.GetString());
                Assert.Equal(expected, traits);
            }
        }

        [Fact]
        public void SavedTraitsAreReusedAndChosenAgainForAKnownGender()
        {
            using var folder = new TempFolder();
            var player = new ProfileSnapshot
            {
                Name = "Jak Stewart", Age = 21, Nationality = "English", Position = "Goalkeeper", Club = "Example FC", Height = "190 cm",
                Technical = new Dictionary<string, object> { ["Passing"] = 12, ["First Touch"] = 7, ["Kicking"] = "11-14" },
                Mental = new Dictionary<string, object> { ["Decisions"] = 14, ["Bravery"] = 5, ["Composure"] = "12–12" },
            };
            string first = Prompts.ProfilePrompt(player, "111", folder.Path);
            Assert.True(File.Exists(Path.Combine(folder.Path, ".regeneratefm-appearances", "111.json")));
            Assert.Equal(first, Prompts.ProfilePrompt(player, "111", folder.Path));
            player.Gender = "female";
            Prompts.ProfilePrompt(player, "111", folder.Path);
            var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder.Path, ".regeneratefm-appearances", "111.json")));
            Assert.Equal("female", saved.RootElement.GetProperty("gender").GetString());
            Assert.Throws<ArgumentException>(() => Prompts.ProfilePrompt(player, "x", folder.Path));
        }

        // Real players the model can't know, at one club and with the same FM
        // ethnicity, skin and hair, came out as one face: each now has their own
        // appearance traits and shade of FM's hair colour, saved like a newgen's.
        [Fact]
        public void RealTeamMatesWithTheSameLookInFMGetTheirOwnAppearance()
        {
            using var folder = new TempFolder();
            ProfileSnapshot Real(string name, int age) => new ProfileSnapshot
            {
                Name = name, Age = age, Nationality = "Scotland", Position = "Defender (Centre)", Club = "Edinburgh City",
                Gender = "male", Ethnicity = "NorthernEuropean", SkinTone = "White2", HairColour = "dark brown", Likeness = true,
            };
            var ids = new[] { "61097660", "61096166", "61089385", "61082163", "61043948", "2000412771", "2000115075" };
            var prompts = ids.Select(id => Prompts.ProfilePrompt(Real("Sam Smith", 23), id, folder.Path)).ToList();
            Assert.Equal(ids.Length, prompts.Distinct().Count());
            Assert.All(prompts, prompt =>
            {
                Assert.Contains("Make it look like Sam Smith as they look now. Ethnicity: white Northern European, with fair skin; " +
                                "follow this over any other appearance detail. Natural hair colour: ", prompt);
                Assert.Contains("Where you can't be sure how Sam Smith looks, use this individual appearance instead of a generic " +
                                "footballer's face. Individual appearance: ", prompt);
                Assert.Contains("Make them an ordinary-looking person rather than a model", prompt);
            });
            // Saved, so the next face for the same player is described the same way.
            Assert.True(File.Exists(Path.Combine(folder.Path, ".regeneratefm-appearances", "61097660.json")));
            Assert.Equal(prompts[0], Prompts.ProfilePrompt(Real("Sam Smith", 23), ids[0], folder.Path));
            Assert.True(prompts.Select(prompt => Regex.Match(prompt, "Natural hair colour: ([^.]+)\\.").Groups[1].Value).Distinct().Count() > 1);
        }

        private static ProfileSnapshot WithAttributes(string ethnicity, params (string Name, object Score)[] attributes)
        {
            var profile = new ProfileSnapshot { Ethnicity = ethnicity };
            foreach (var (name, score) in attributes)
                profile.Mental[name] = score;
            return profile;
        }

        private static List<Dictionary<string, string>> Squad(int count, int age, string gender, ProfileSnapshot profile) =>
            Enumerable.Range(0, count).Select(i => Appearance.AppearanceTraits("seed" + i, age, gender, null, profile)).ToList();

        private static readonly string[] StandoutHairstyles =
        {
            "shoulder-length hair tucked behind the ears", "long hair tied back in a bun",
            "a modern mullet, short at the sides and longer at the back", "a tall, swept-up quiff",
            "a curtained haircut with a centre parting", "thick, jaw-length curly hair",
        };

        private static bool HasStandoutHair(Dictionary<string, string> traits) =>
            StandoutHairstyles.Any(style => traits["hair"].StartsWith(style + ";", StringComparison.Ordinal));

        [Fact]
        public void HairstylesSuitFMsEthnicity()
        {
            string[] coiled = { "coiled", "cornrows", "dreadlocks", "afro", "twists", "line-up", "high-top" };
            string Hair(Dictionary<string, string> traits) => traits["hair"].Split(';')[0];
            foreach (string gender in new[] { "male", "female" })
            {
                var white = Squad(400, 27, gender, WithAttributes("NorthernEuropean")).Select(Hair).ToList();
                Assert.DoesNotContain(white, hair => coiled.Any(hair.Contains));
                var eastAsian = Squad(400, 27, gender, WithAttributes("EastAsian")).Select(Hair).ToList();
                Assert.DoesNotContain(eastAsian, hair => coiled.Any(hair.Contains) || hair.Contains("curl"));
                var black = Squad(400, 27, gender, WithAttributes("AfricanCaribbean")).Select(Hair).ToList();
                Assert.Contains(black, hair => coiled.Any(hair.Contains));
                Assert.DoesNotContain(black, hair => hair.Contains("straight") || hair.Contains("fringe") || hair.Contains("side-parted"));
                // Not knowing the ethnicity gives no coiled hairstyles to sway the model's guess.
                Assert.DoesNotContain(Squad(400, 27, gender, null).Select(Hair), hair => coiled.Any(hair.Contains));
            }
            // Eye colour suits the ethnicity, and is left out when it isn't known.
            Assert.DoesNotContain(Squad(200, 27, "male", WithAttributes("EastAsian")), traits => traits["eyes"].Contains("blue"));
            Assert.Contains(Squad(200, 27, "male", WithAttributes("NorthernEuropean")), traits => traits["eyes"].Contains("blue"));
            Assert.All(Squad(50, 27, "male", null), traits => Assert.Matches("^[a-z ,-]+ eyes$", traits["eyes"]));
            Assert.DoesNotContain(Squad(50, 27, "male", null), traits => traits["eyes"].Contains("brown") || traits["eyes"].Contains("blue"));
        }

        [Fact]
        public void StandoutLooksAreRareAndFlairMakesThemLikelier()
        {
            double Share(ProfileSnapshot profile) => Squad(2000, 27, "male", profile).Count(HasStandoutHair) / 2000.0;
            double usual = Share(WithAttributes("NorthernEuropean", ("Flair", 10)));
            Assert.InRange(usual, 0.05, 0.13);
            Assert.InRange(Share(WithAttributes("NorthernEuropean", ("Flair", 17))), usual * 2, 0.35);
            Assert.InRange(Share(WithAttributes("NorthernEuropean", ("Eccentricity", "15-18"))), usual * 2, 0.35);
            // Most of a squad looks ordinary.
            var squad = Squad(2000, 27, "male", WithAttributes("NorthernEuropean"));
            Assert.InRange(squad.Count(traits => traits["detail"] == "ordinary skin with a few small blemishes") / 2000.0, 0.3, 0.6);
            Assert.InRange(squad.Count(traits => traits["facialHair"] == "a full, thick beard") / 2000.0, 0.015, 0.045);
            Assert.InRange(squad.Count(traits => traits["facialHair"] == "a thick moustache") / 2000.0, 0.015, 0.045);
        }

        [Fact]
        public void AttributesShapeTheExpression()
        {
            int Count(ProfileSnapshot profile, params string[] expressions) =>
                Squad(2000, 27, "male", profile).Count(traits => expressions.Contains(traits["expression"]));
            string[] intense = { "a serious, intense stare", "a guarded look with a slightly furrowed brow" };
            Assert.True(Count(WithAttributes(null, ("Aggression", 17)), intense) > 2 * Count(WithAttributes(null, ("Aggression", 10)), intense));
            Assert.Equal(0, Count(WithAttributes(null, ("Aggression", 17)), "a broad, easy smile showing teeth"));
            Assert.True(Count(WithAttributes(null, ("Aggression", 4)), "a broad, easy smile showing teeth") >
                        Count(WithAttributes(null, ("Aggression", 10)), "a broad, easy smile showing teeth"));
            Assert.True(Count(WithAttributes(null, ("Leadership", 18)), "a composed, self-assured look") >
                        2 * Count(WithAttributes(null, ("Leadership", 10)), "a composed, self-assured look"));
            // An unknown or hidden attribute counts as average.
            Assert.Equal(Squad(50, 27, "male", WithAttributes(null, ("Aggression", 10))), Squad(50, 27, "male", WithAttributes(null)));
        }

        // A physical attribute the plugin couldn't put into English (FM in
        // French: "Vitesse") is described as shown, after the English ones,
        // rather than stopping the face.
        [Fact]
        public void APhysicalAttributeNotInEnglishIsDescribedAsShown()
        {
            var player = new ProfileSnapshot
            {
                Name = "Wes Houghton", Age = 15, Nationality = "Angleterre", Position = "Gardien de but", Club = "Leicester U18", Height = "186 cm",
                Physical = new Dictionary<string, object> { ["Vitesse"] = 5, ["Strength"] = 4, ["Acceleration"] = 4 },
                Goalkeeping = new Dictionary<string, object> { ["Communication"] = 7, ["Handling"] = 11, ["Reflexes"] = 11 },
                Mental = new Dictionary<string, object> { ["Decisions"] = 12, ["Bravery"] = 8, ["Leadership"] = 11 },
            };
            Assert.Contains("Physical stats: Acceleration 4/20, Strength 4/20, Vitesse 5/20. ", Prompts.ProfilePrompt(player, "2002108127", null));
        }

        [Fact]
        public void StrengthShowsInTheNeckAsItIsNow()
        {
            using var folder = new TempFolder();
            string Prompt(object strength) => Prompts.ProfilePrompt(new ProfileSnapshot
            {
                Name = "Sam Smith", Age = 27, Nationality = "Scotland", Position = "Goalkeeper", Club = "Edinburgh City",
                Gender = "male", Ethnicity = "NorthernEuropean", SkinTone = "White2", HairColour = "dark brown", Likeness = true,
                Physical = new Dictionary<string, object> { ["Strength"] = strength },
            }, "61078189", folder.Path);
            Assert.Contains(", and a thick, muscular neck;", Prompt(17));
            Assert.Contains(", and a slender neck and slight build;", Prompt("4-6"));
            Assert.DoesNotContain("neck", Prompt(11).Split(new[] { "Individual appearance: " }, StringSplitOptions.None)[1].Split('.')[0]);
            Assert.DoesNotContain("understated", Prompt(11));
            Assert.Contains("Show these features clearly", Prompt(11));
        }

        [Fact]
        public void SavedTraitsAreChosenAgainForAKnownEthnicityOrAMissingKind()
        {
            using var folder = new TempFolder();
            var player = new ProfileSnapshot
            {
                Name = "Sam Smith", Age = 23, Nationality = "Scotland", Position = "Striker", Club = "Edinburgh City", Gender = "male", Likeness = true,
            };
            string path = Path.Combine(folder.Path, ".regeneratefm-appearances", "222.json");
            Prompts.ProfilePrompt(player, "222", folder.Path);
            Assert.False(JsonDocument.Parse(File.ReadAllText(path)).RootElement.TryGetProperty("ethnicity", out _));
            player.Ethnicity = "AfricanCaribbean";
            string known = Prompts.ProfilePrompt(player, "222", folder.Path);
            Assert.Equal("AfricanCaribbean", JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("ethnicity").GetString());
            Assert.Equal(known, Prompts.ProfilePrompt(player, "222", folder.Path));
            // Not knowing it later keeps the traits chosen for it.
            player.Ethnicity = null;
            Assert.Contains(Regex.Match(known, "Individual appearance: [^.]+").Value, Prompts.ProfilePrompt(player, "222", folder.Path));
            // Traits saved with only five kinds (before eyes and a detail) are chosen again with all seven.
            File.WriteAllText(path, "{\"schemaVersion\": 1, \"personId\": \"222\", \"gender\": \"male\", \"traits\": {" +
                                    "\"face\": \"a broad face\", \"features\": \"a long nose\", \"hair\": \"a buzz cut; hair colour: black\", " +
                                    "\"facialHair\": \"clean-shaven\", \"expression\": \"a smile\"}}");
            Prompts.ProfilePrompt(player, "222", folder.Path);
            var saved = JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("traits");
            Assert.Equal(new[] { "detail", "expression", "eyes", "face", "facialHair", "features", "hair" },
                         saved.EnumerateObject().Select(trait => trait.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());
            Assert.NotEqual("a broad face", saved.GetProperty("face").GetString());
        }

        // A real player FM hasn't drawn in a match: the model was told only their
        // nationality and drew a dual national as the country's most common look.
        [Fact]
        public void ARealPersonWithoutAKnownEthnicityIsGuessedFromTheirNameAndOtherNationalities()
        {
            var player = new ProfileSnapshot
            {
                Name = "Jonas Okafor", Age = 19, Nationality = "Deutschland", OtherNationalities = new[] { "Nigeria" }, Position = "Stürmer",
                Club = "Example FC", Gender = "male", Likeness = true,
            };
            string prompt = Prompts.ProfilePrompt(player, "333", null);
            Assert.Contains("Nationality: Deutschland; other nationality: Nigeria.", prompt);
            Assert.Contains("If you don't know how Jonas Okafor looks, give them the most likely ethnicity and skin tone", prompt);
            Assert.Contains("and their other nationality, Nigeria, which often reflects family heritage", prompt);
            Assert.Contains("the most common look for their nationality (Deutschland) when their name or other nationality suggests otherwise", prompt);
            // Without one, the guess is from the name alone; FM's ethnicity needs no guess.
            player.OtherNationalities = null;
            Assert.DoesNotContain("other nationalit", Prompts.ProfilePrompt(player, "333", null));
            player.Ethnicity = "AfricanCaribbean";
            Assert.DoesNotContain("most likely ethnicity", Prompts.ProfilePrompt(player, "333", null));
            // The same nation twice, or a nationality too long to be one, isn't sent.
            player.OtherNationalities = new[] { "deutschland" };
            Assert.DoesNotContain("other nationalit", Prompts.ProfilePrompt(player, "333", null));
            player.OtherNationalities = new[] { new string('x', 121) };
            Assert.Throws<ArgumentException>(() => Prompts.ProfilePrompt(player, "333", null));
        }

        // Musiala is German, English and Nigerian: FM27's NationalitiesText
        // lists all three, and the prompt names both after the first.
        [Fact]
        public void EveryOtherNationalityIsSent()
        {
            Assert.Equal(new[] { "English", "Nigerian" }, Prompts.OtherNationsFromList("German, English, Nigerian"));
            Assert.Equal(new[] { "Nigerian" }, Prompts.OtherNationsFromList("English, Nigerian"));
            Assert.Empty(Prompts.OtherNationsFromList("English"));
            Assert.Empty(Prompts.OtherNationsFromList(""));
            Assert.Equal(new[] { "Nigerian" }, Prompts.OtherNationsFromList("English, Nigerian, nigerian, "));
            // Lists in other scripts split at their own commas; one joined with
            // a word can't be split, so it names none (the plugin then uses the
            // second nationality's own name).
            Assert.Equal(new[] { "英格兰", "尼日利亚" }, Prompts.OtherNationsFromList("德国、英格兰、尼日利亚"));
            Assert.Equal(new[] { "英格兰" }, Prompts.OtherNationsFromList("德国，英格兰"));
            Assert.Empty(Prompts.OtherNationsFromList("Anglais et Nigérian"));
            var player = new ProfileSnapshot
            {
                Name = "Jamal Musiala", Age = 23, Nationality = "Germany", OtherNationalities = Prompts.OtherNationsFromList("German, English, Nigerian"),
                Position = "Attacking Midfielder", Club = "FC Bayern München", Gender = "male", Likeness = true,
            };
            string prompt = Prompts.ProfilePrompt(player, "28124579", null);
            Assert.Contains("Nationality: Germany; other nationalities: English and Nigerian.", prompt);
            Assert.Contains("and their other nationalities, English and Nigerian, which often reflect family heritage", prompt);
            Assert.Contains("when their name or other nationalities suggest otherwise", prompt);
            // No more than three are sent.
            player.OtherNationalities = new[] { "A", "B", "C", "D" };
            Assert.Contains("other nationalities: A, B and C.", Prompts.ProfilePrompt(player, "28124579", null));
            var staff = new ProfileSnapshot
            {
                Type = "staff", Name = "Mikel Arteta", Age = 44, Nationality = "Spain", OtherNationalities = new[] { "Basque" },
                JobTitle = "Manager", Club = "Arsenal", Gender = "male",
            };
            Assert.Contains("nationality Spain, other nationality Basque, job title Manager", Prompts.ProfilePrompt(staff, "1", null));
        }

        // Each person starts greying at their own age, and only gets greyer.
        [Fact]
        public void HairGreysWithAgeFromEachPersonsOwnOnset()
        {
            // Chosen once, at 30, and saved, as a person's traits are.
            using var folder = new TempFolder();
            string Hair(string id, int age) => Appearance.PromptTraits("Sam Smith", age, id, folder.Path, "male", null,
                new ProfileSnapshot { Ethnicity = "NorthernEuropean", Age = age })["hair"];
            string[] stages = { "", "with a little grey at the temples", "now salt-and-pepper", "now mostly grey", "now white or nearly white" };
            int Stage(string hair) => Array.FindLastIndex(stages, stage => stage.Length == 0 || hair.EndsWith(stage, StringComparison.Ordinal));
            var onsets = new HashSet<int>();
            for (int i = 0; i < 60; i++)
            {
                string id = (1000 + i).ToString();
                if (Hair(id, 30) == "a shaved head")
                    continue;
                Assert.Equal(0, Stage(Hair(id, 32)));
                Assert.Equal(4, Stage(Hair(id, 85)));
                int last = 0;
                for (int age = 32; age <= 85; age++)
                {
                    int stage = Stage(Hair(id, age));
                    Assert.True(stage >= last, id + " got less grey at " + age);
                    if (stage == 1 && last == 0)
                        onsets.Add(age);
                    last = stage;
                }
            }
            Assert.True(onsets.Count >= 10);
            Assert.True(onsets.Min() >= 33 && onsets.Max() <= 54);
            // FM's own grey isn't greyed again.
            var grey = Appearance.PromptTraits("Sam Smith", 70, "1001", folder.Path, "male", null,
                new ProfileSnapshot { Ethnicity = "NorthernEuropean", HairColour = "grey", Age = 70 })["hair"];
            Assert.EndsWith("hair colour: grey", grey);
        }

        // Few moustaches and beards, older men's hair thins rather than keeping a
        // young man's style, and some staff wear glasses or are heavier-set.
        [Fact]
        public void FacialHairAndOlderLooksAreVaried()
        {
            var men = Enumerable.Range(0, 2000).Select(i => Appearance.AppearanceTraits("m" + i, 27, "male")).ToList();
            double Share(Func<Dictionary<string, string>, bool> test) => men.Count(test) / (double)men.Count;
            Assert.InRange(Share(traits => traits["facialHair"] == "clean-shaven"), 0.35, 0.48);
            Assert.InRange(Share(traits => traits["facialHair"].Contains("moustache")), 0.02, 0.08);
            Assert.InRange(Share(traits => traits["facialHair"].Contains("beard") || traits["facialHair"].Contains("goatee")), 0.10, 0.22);
            var older = Enumerable.Range(0, 2000).Select(i => Appearance.AppearanceTraits("o" + i, 55, "male")).ToList();
            Assert.DoesNotContain(older, traits => traits["hair"].Contains("mullet") || traits["hair"].Contains("quiff") ||
                                                   traits["hair"].Contains("curtained") || traits["hair"].Contains("high-top"));
            Assert.True(older.Count(traits => Regex.IsMatch(traits["hair"], "reced|thinning|balding")) > older.Count / 4);
            var staff = Enumerable.Range(0, 2000).Select(i => Appearance.AppearanceTraits("s" + i, 50, "male", null,
                new ProfileSnapshot { Type = "staff" })).ToList();
            Assert.InRange(staff.Count(traits => traits["detail"].Contains("glasses")) / 2000.0, 0.12, 0.30);
            Assert.InRange(staff.Count(traits => traits["face"].Contains("heavier-set") || traits["face"].Contains("double chin")) / 2000.0,
                           0.25, 0.50);
            // Players get neither.
            Assert.DoesNotContain(older, traits => traits["detail"].Contains("glasses") || traits["face"].Contains("heavier-set"));
        }

        [Fact]
        public void FMsHairColourBecomesAShadeOfItForAWhiteNorthernEuropean()
        {
            var shades = Enumerable.Range(0, 40).Select(i => Appearance.HairShade("dark brown", "NorthernEuropean", i.ToString())).ToList();
            Assert.Equal(new[] { "chestnut brown", "dark brown", "medium brown", "mousy light brown", "very dark brown" },
                         shades.Distinct().OrderBy(shade => shade).ToArray());
            Assert.Equal(Appearance.HairShade("ginger", "NorthernEuropean", "7"), Appearance.HairShade("ginger", "NorthernEuropean", "7"));
            Assert.Equal("dark brown", Appearance.HairShade("dark brown", "AfricanCaribbean", "7"));
            Assert.Equal("black", Appearance.HairShade("black", "NorthernEuropean", "7"));
            // Relatives share a family's seed, and so a shade.
            Assert.Equal("family:12", Appearance.ShadeSeed("Sam Smith", "34", "family:12"));
            Assert.Equal("34", Appearance.ShadeSeed("Sam Smith", "34", null));
        }
    }

    public sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "regeneratefm-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string Combine(params string[] parts) => System.IO.Path.Combine(new[] { Path }.Concat(parts).ToArray());

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
