using Common;
using Simulation;
using System.Text.Json.Nodes;

namespace Tests
{
    /// <summary>
    /// Maps from a seed (MapGenerator.GenerateSeededClassic), which a page previews by itself (Web/src/mapgen.js): the random
    /// numbers as the page's, the same map for the same seed, the desert in the center on request, no two red numbers side
    /// by side, and every map of the fixture both sides check (Web/test/fixtures/seeded-maps.json)
    /// </summary>
    public class SeededMapTests
    {
        [Fact]
        public void TheRandomNumbersAreThePagesBitForBit()
        {
            // Mulberry32 as the page computes it (node: the first three numbers of three seeds)
            (uint seed, uint[] expected)[] cases = [(1, [2693262067, 11749833, 2265367787]), (42, [2581720956, 1925393290, 3661312704]),
                (4294967295, [3850105811, 813802916, 3073704848])];
            foreach ((uint seed, uint[] expected) in cases)
            {
                SeededRandom random = new(seed);
                uint[] got = [random.Next(), random.Next(), random.Next()];
                Assert.Equal(expected, got);
            }
            // A number below n is the next 32 bits scaled down: never n, and the lowest and highest bits reach both ends
            SeededRandom below = new(7);
            Assert.All(Enumerable.Range(0, 1000).Select(_ => below.Below(19)), n => Assert.InRange(n, 0, 18));
        }

        private static string Fingerprint(Board board) =>
            string.Join(";", board.Map.Values.Select(t => $"{t.X},{t.Y},{t.Type},{t.Number}")) + "|" + string.Join(";", board.Ports.Select(p => $"{p.AnchorTileX},{p.AnchorTileY},{p.Type}"));

        [Fact]
        public void TheRandomMapsOfASeededGameStayTheOnesTheyWere()
        {
            // The maps GenerateRandomClassic made from the thread's seeded numbers before the seeded maps came (600 of them,
            // with the next number after each): data sets and games rebuild their maps from these seeds
            System.Text.StringBuilder dump = new();
            for (int seed = 1; seed <= 300; seed++)
                foreach (bool center in new[] { false, true })
                {
                    TestUtil.Seed(seed);
                    Board b = MapGenerator.GenerateRandomClassic(center);
                    dump.Append(string.Join(";", b.Map.Values.Select(t => $"{t.X},{t.Y},{t.Type},{t.Number}")) + "|"
                        + string.Join(";", b.Ports.Select(p => $"{p.AnchorTileX},{p.AnchorTileY},{p.AnchorDirection},{p.Type}")) + "|" + b.Robber?.X + "," + b.Robber?.Y
                        + "|" + Utils.Random.Next(1000000) + "\n");
                }
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(dump.ToString()))).ToLowerInvariant();
            Assert.Equal("363094d16458f0fb94456ab09d6a129beb0bc215828cc95280180f5fb0d964ef", hash);
        }

        [Fact]
        public void TheSameSeedGivesTheSameMapAndTheDesertGoesToTheCenterOnRequest()
        {
            Assert.Equal(Fingerprint(MapGenerator.GenerateSeededClassic(1234)), Fingerprint(MapGenerator.GenerateSeededClassic(1234)));
            Assert.NotEqual(Fingerprint(MapGenerator.GenerateSeededClassic(1234)), Fingerprint(MapGenerator.GenerateSeededClassic(1235)));
            // The thread's own random numbers are left alone: a seeded map takes none of them
            TestUtil.Seed(5);
            int before = Utils.Random.Next(1000);
            TestUtil.Seed(5);
            MapGenerator.GenerateSeededClassic(99);
            Assert.Equal(before, Utils.Random.Next(1000));

            for (uint seed = 0; seed < 200; seed++)
            {
                Board centered = MapGenerator.GenerateSeededClassic(seed, centerDesert: true);
                Assert.Equal(Tile.TileType.Desert, centered.Map.GetTile(3, 3).Type);
                Assert.Equal((3, 3), (centered.Robber!.X, centered.Robber.Y));
                Board anywhere = MapGenerator.GenerateSeededClassic(seed);
                Assert.Single(anywhere.Map.Values, t => t.Type == Tile.TileType.Desert);
                // No red number beside another
                foreach (Board board in new[] { centered, anywhere })
                    foreach (Tile tile in board.Map.Values.Where(t => t.Number is 6 or 8))
                        Assert.DoesNotContain(board.Map.GetNeighbors(tile.X, tile.Y), n => n.Number is 6 or 8);
            }
        }

        // The cases the page checks too
        internal static readonly (uint seed, bool centerDesert)[] FixtureCases = [(1, false), (1, true), (42, false), (2026, true), (123456789, false), (4294967295, true)];

        internal static JsonObject FixtureMap(uint seed, bool centerDesert)
        {
            Board board = MapGenerator.GenerateSeededClassic(seed, centerDesert);
            JsonObject view = WebView.BoardView(board, []);
            return new JsonObject
            {
                ["seed"] = seed,
                ["centerDesert"] = centerDesert,
                // The land, as the page's view has it (water and the rest are the same on every classic map)
                ["tiles"] = new JsonArray([.. view["tiles"]!.AsArray().Where(t => (string?)t!["type"] is not ("Water" or "NonPlayable"))
                    .Select(t => (JsonNode)new JsonArray((int)t!["x"]!, (int)t["y"]!, (string)t["type"]!, t["number"]?.DeepClone(), (int)t["pips"]!))]),
                ["ports"] = new JsonArray([.. board.Ports.Zip(view["ports"]!.AsArray()).Select(p => (JsonNode)new JsonArray(p.First.AnchorTileX, p.First.AnchorTileY,
                    (string)p.Second!["type"]!, (float)p.Second["leftAngle"]!, (float)p.Second["rightAngle"]!))]),
                ["robber"] = new JsonArray(board.Robber!.X, board.Robber.Y),
            };
        }

        [Fact]
        public void EveryMapOfTheFixtureIsTheOneThePageDraws()
        {
            // The page's fixture in the source tree, beside the Tests folder
            string path = Path.Combine(Path.GetDirectoryName(TestUtil.SourceFixtureDirectory())!, "..", "Web", "test", "fixtures", "seeded-maps.json");
            JsonArray maps = [.. FixtureCases.Select(c => (JsonNode)FixtureMap(c.seed, c.centerDesert))];
            // LANZENBRECHER_WRITE_FIXTURE=1 writes the fixture afresh (then check its diff before committing it)
            if (Environment.GetEnvironmentVariable("LANZENBRECHER_WRITE_FIXTURE") == "1")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, maps.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
            }
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(path)), maps), "The seeded maps differ from the page's fixture.");
        }
    }
}
