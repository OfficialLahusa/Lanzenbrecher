using Agents;
using Agents.Inference;
using Agents.MCTS;
using Common;
using OpenSeat;
using System.Text.Json.Nodes;
using static Tests.FreeTradeTests;

namespace Tests
{
    /// <summary>
    /// The acceptance model of trade offers (AcceptanceModel, TradeOffers.Acceptance): the probability by the fitted logistic
    /// formula, the weights read from fit_acceptance.py's output, and offers judged by their expected gain when each partner
    /// accepts with its own probability and the offerer takes the best accepting partner
    /// </summary>
    public class AcceptanceModelTests
    {
        private const ResourceCardType Lumber = ResourceCardType.Lumber, Brick = ResourceCardType.Brick, Ore = ResourceCardType.Ore;

        // Weights with every term of its own size, so a term read wrong changes the result
        private static readonly AcceptanceModel Model = new(Bias: -1.0, PartnerGain: 0.3, OwnGain: 0.07, Lopsided: -0.11, OwnPublicPoints: -0.25,
            Shapes: [0.01, -0.02, 0.03, 0.4, 0.05, -0.06, 0.7, -0.08, 0.09]);

        // The formula written out: gains in percentage points, shape a:b at (a - 1) * 3 + (b - 1)
        private static double Expected(double partnerGain, double ownGain, int points, int given, int asked)
        {
            double partner = 100 * partnerGain, own = 100 * ownGain;
            double z = -1.0 + 0.3 * partner + 0.07 * own - 0.11 * Math.Max(0, own - partner) - 0.25 * points;
            if (given is >= 1 and <= 3 && asked is >= 1 and <= 3) z += Model.Shapes[(given - 1) * 3 + asked - 1];
            return 1 / (1 + Math.Exp(-z));
        }

        [Fact]
        public void TheProbabilityIsTheFittedLogisticFormula()
        {
            foreach ((double partner, double own, int points, int given, int asked) in new[] {
                (0.01, 0.03, 5, 2, 1), (-0.02, 0.01, 8, 1, 1), (0.04, 0.0, 2, 3, 1), (0.0, 0.02, 0, 1, 3), (0.01, 0.01, 4, 4, 1) })
                Assert.Equal(Expected(partner, own, points, given, asked), Model.Probability(partner, own, points, given, asked), 12);
            // The lopsided part only counts where we gain more than the partner
            Assert.Equal(Model.Probability(0.02, 0.01, 3, 1, 1), 1 / (1 + Math.Exp(-(-1.0 + 0.3 * 2 + 0.07 * 1 - 0.25 * 3 + 0.01))), 12);
        }

        [Fact]
        public void TheWeightsAreReadFromTheFit()
        {
            string path = Path.Combine(Path.GetTempPath(), "lanzenbrecher-acceptance-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                string shapes = string.Join(", ", Enumerable.Range(0, 9).Select(i => $"\"shape {i / 3 + 1}:{i % 3 + 1}\": {Model.Shapes[i].ToString(System.Globalization.CultureInfo.InvariantCulture)}"));
                File.WriteAllText(path, "{\"all runs\": {\"answers\": 3, \"weights\": {\"bias\": -1.0, \"partner gain\": 0.3, \"own gain\": 0.07, "
                    + "\"own gain above the partner's\": -0.11, \"own public points\": -0.25, " + shapes + "}}, \"other\": {\"weights\": {\"bias\": 5.0}}}");
                AcceptanceModel loaded = AcceptanceModel.Load(path);
                Assert.Equal((Model.Bias, Model.PartnerGain, Model.OwnGain, Model.Lopsided, Model.OwnPublicPoints), (loaded.Bias, loaded.PartnerGain, loaded.OwnGain, loaded.Lopsided, loaded.OwnPublicPoints));
                Assert.Equal(Model.Shapes, loaded.Shapes);
                // A data set without every weight is refused
                Assert.Throws<InvalidDataException>(() => AcceptanceModel.Load(path, "other"));
                Assert.Throws<InvalidDataException>(() => AcceptanceModel.Load(path, "missing"));
            }
            finally
            {
                File.Delete(path);
            }
        }

        // Every player's value: its hand's value less half the others' mean, so trades move it predictably and our gain from
        // the same terms differs by partner (the partner's hand value changes differently)
        private static double[] HandValues(IReadOnlyList<GameState> states) => states.SelectMany(s =>
        {
            double[] hands = s.Players.Select(p => (double)TradeDecisions.HandValue(p.ResourceCards)).ToArray();
            return hands.Select(h => h - 0.5 * (hands.Sum() - h) / (hands.Length - 1));
        }).ToArray();

        private static (GameState state, sbyte active) Table()
        {
            (GameState state, sbyte active) = MainPhase(seed: 3);
            state.Players[active].ResourceCards = Cards((Lumber, 3), (Brick, 1), (Ore, 1));
            // One partner holds only a brick, so it can't pay most asks; the other two hold different hands, so the same terms
            // move their hand values, and so our gain, differently
            state.Players[Seat(active, 2)].ResourceCards = Cards((Brick, 1));
            state.Players[Seat(active, 3)].ResourceCards = Cards((Lumber, 1), (ResourceCardType.Wool, 3), (ResourceCardType.Grain, 3), (Ore, 3));
            state.Players[active].VictoryPoints.SettlementPoints = 4;
            return (state, active);
        }

        // Every candidate's expected gain in one world under the model, written out: the partners who hold the asked cards and
        // with whom we gain more than the margin, best gain first, answering independently, the best accepting one trading.
        // Our public points are this world's
        private static double[] ExpectedInWorld(GameState world, sbyte active, byte recipients,
            IReadOnlyList<(CardSet<ResourceCardType> give, CardSet<ResourceCardType> get)> candidates, out int negativePartners)
        {
            double[] before = HandValues([world]), expected = new double[candidates.Count];
            VictoryPointTracker ours = world.Players[active].VictoryPoints;
            int points = (int)(ours.Total - ours.DevelopmentCardPoints);
            negativePartners = 0;
            for (int c = 0; c < candidates.Count; c++)
            {
                var partners = new List<(double gain, double q)>();
                for (int p = 0; p < 4; p++)
                {
                    if ((recipients & 1 << p) == 0 || !world.Players[p].ResourceCards.Contains(candidates[c].get)) continue;
                    double[] after = HandValues([TradeDecisions.AfterTrade(world, active, p, candidates[c].give, candidates[c].get)]);
                    double own = after[active] - before[active], partner = after[p] - before[p];
                    if (own <= TradeDecisions.ValueMargin) continue;
                    if (partner < 0) negativePartners++;
                    partners.Add((own, Expected(partner, own, points, (int)candidates[c].give.Count(), (int)candidates[c].get.Count())));
                }
                double noneYet = 1;
                foreach ((double gain, double q) in partners.OrderByDescending(x => x.gain))
                {
                    expected[c] += noneYet * q * gain;
                    noneYet *= 1 - q;
                }
            }
            return expected;
        }

        // The rule without a model, written out: the best gain among the partners who hold the asked cards and gain more than
        // the answer margin themselves, if it beats the margin of a pick (0 if nobody accepts)
        private static double[] RuleInWorld(GameState world, sbyte active, byte recipients,
            IReadOnlyList<(CardSet<ResourceCardType> give, CardSet<ResourceCardType> get)> candidates)
        {
            double[] before = HandValues([world]), best = new double[candidates.Count];
            for (int c = 0; c < candidates.Count; c++)
            {
                for (int p = 0; p < 4; p++)
                {
                    if ((recipients & 1 << p) == 0 || !world.Players[p].ResourceCards.Contains(candidates[c].get)) continue;
                    double[] after = HandValues([TradeDecisions.AfterTrade(world, active, p, candidates[c].give, candidates[c].get)]);
                    double own = after[active] - before[active], partner = after[p] - before[p];
                    if (partner > TradeDecisions.ValueMargin && own > TradeDecisions.ValueMargin && own > best[c]) best[c] = own;
                }
            }
            return best;
        }

        [Fact]
        public void AnOfferIsWorthTheExpectedGainOfTheBestAcceptingPartner()
        {
            (GameState state, sbyte active) = Table();
            (byte recipients, var candidates) = TradeOffers.OfferCandidates(state, active);
            double[] gains = TradeOffers.ExpectedGains([state], active, recipients, candidates, HandValues, acceptance: Model);
            VictoryPointTracker ours = state.Players[active].VictoryPoints;
            Assert.True(ours.Total - ours.DevelopmentCardPoints >= 4, "our public points should carry weight in the test");
            double[] expected = ExpectedInWorld(state, active, recipients, candidates, out int negativePartners);
            for (int c = 0; c < candidates.Count; c++) Assert.Equal(expected[c], gains[c], 10);
            // Partners who lose by the trade still accept sometimes, so they count
            Assert.True(negativePartners > 0, "no partner loses by a trade with a gain for us, so that case goes untested");
            Assert.Contains(gains, g => g > 0);
            // Without the model the rule of the margin decides, as before, and it values the offers otherwise than the model
            double[] rule = TradeOffers.ExpectedGains([state], active, recipients, candidates, HandValues), ruleExpected = RuleInWorld(state, active, recipients, candidates);
            for (int c = 0; c < candidates.Count; c++) Assert.Equal(ruleExpected[c], rule[c], 10);
            Assert.Contains(Enumerable.Range(0, candidates.Count), c => Math.Abs(rule[c] - gains[c]) > 1e-6);
        }

        [Fact]
        public void OverSeveralWorldsAnOfferIsWorthItsMeanGainWithOurPointsInEachWorld()
        {
            (GameState state, sbyte active) = Table();
            // A second world (as the fair seat draws them): other hands for two partners and fewer public points for us, so the
            // same offer gains and is accepted otherwise there
            GameState other = new(state);
            other.Players[Seat(active, 2)].ResourceCards = Cards((Lumber, 2), (Ore, 2));
            other.Players[Seat(active, 3)].ResourceCards = Cards((Brick, 2), (ResourceCardType.Wool, 1), (ResourceCardType.Grain, 2));
            other.Players[active].VictoryPoints.SettlementPoints = 2;
            Assert.Equal(4, state.Players[active].VictoryPoints.SettlementPoints);
            (byte recipients, var candidates) = TradeOffers.OfferCandidates(state, active);

            double[] gains = TradeOffers.ExpectedGains([state, other], active, recipients, candidates, HandValues, acceptance: Model);
            double[] first = ExpectedInWorld(state, active, recipients, candidates, out _), second = ExpectedInWorld(other, active, recipients, candidates, out _);
            for (int c = 0; c < candidates.Count; c++) Assert.Equal((first[c] + second[c]) / 2, gains[c], 10);
            // Both worlds have offers worth something and they differ, so a sum instead of the mean or one world's points or
            // hands for both would show
            Assert.Contains(Enumerable.Range(0, candidates.Count), c => first[c] > 0 && second[c] > 0 && Math.Abs(first[c] - second[c]) > 1e-4);

            // The rule averages over the worlds the same way
            double[] rule = TradeOffers.ExpectedGains([state, other], active, recipients, candidates, HandValues);
            double[] ruleFirst = RuleInWorld(state, active, recipients, candidates), ruleSecond = RuleInWorld(other, active, recipients, candidates);
            for (int c = 0; c < candidates.Count; c++) Assert.Equal((ruleFirst[c] + ruleSecond[c]) / 2, rule[c], 10);
            Assert.Contains(Enumerable.Range(0, candidates.Count), c => ruleFirst[c] != ruleSecond[c]);
        }

        [Fact]
        public void TheOpenSeatAgentJudgesItsOffersByTheModelInEveryGame()
        {
            StateValueNet net = new(TestUtil.FixturePath("ValueNet", "placements_tiny.onnx"), provider: InferenceProvider.CPU);
            JsonNode before = Replay.Read(TestUtil.FixturePath("OpenSeat", "jsettlers-trading.jsonl.gz")).First(m => m["type"]!.GetValue<string>() == "before").DeepClone();
            before["seat"] = 3;
            SeatAgent with = new(net, TunedSearch.Defaults, 16, 0, TextWriter.Null, acceptance: Model);
            with.Handle(before.DeepClone());
            Assert.Same(Model, with.Offers!.Acceptance);
            // A new game gets a new agent, with the model again
            with.Handle(before.DeepClone());
            Assert.Same(Model, with.Offers!.Acceptance);
            SeatAgent without = new(net, TunedSearch.Defaults, 16, 0, TextWriter.Null);
            without.Handle(before.DeepClone());
            Assert.Null(without.Offers!.Acceptance);
        }

        [Fact]
        public void WithTheModelTheBestExpectedGainIsOfferedAboveItsOwnMargin()
        {
            (GameState state, sbyte active) = Table();
            (byte recipients, var candidates) = TradeOffers.OfferCandidates(state, active);
            double[] gains = TradeOffers.ExpectedGains([state], active, recipients, candidates, HandValues, acceptance: Model);
            int best = Enumerable.Range(0, gains.Length).OrderByDescending(c => gains[c]).ThenBy(c => c).First();

            TradeOffers offers = new() { Acceptance = Model, AcceptanceMargin = 0.001f, Prune = 0 };
            var offer = offers.Decide(new GameState(state), active, _ => [new GameState(state)], HandValues);
            Assert.NotNull(offer);
            Assert.Equal((candidates[best].give, candidates[best].get), (offer.Give, offer.Get));
            Assert.Equal(recipients, offer.Recipients);
            // Nothing is offered when no expected gain beats the model's margin, though the rule's margin would let it
            TradeOffers strict = new() { Acceptance = Model, AcceptanceMargin = (float)gains.Max() + 0.001f, Margin = 0f };
            Assert.Null(strict.Decide(new GameState(state), active, _ => [new GameState(state)], HandValues));
        }
    }
}
