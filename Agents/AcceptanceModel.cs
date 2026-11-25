using System.Text.Json;

namespace Agents
{
    /// <summary>
    /// How likely another player accepts our trade offer, fitted by DatasetProcessing/fit_acceptance.py on the answers of one
    /// kind of opponent (TODO.md "Annahme als Wahrscheinlichkeit statt Regel"): q = sigmoid(Bias + PartnerGain * partner's
    /// gain + OwnGain * our gain + Lopsided * max(0, our gain - partner's gain) + OwnPublicPoints * our public points + the
    /// shape's weight), the gains in percentage points of utility by our own net, the shape by the numbers of cards given
    /// and asked for (Shapes[(given - 1) * 3 + asked - 1], none outside one to three). TradeOffers.Acceptance uses it in place
    /// of the rule that a partner takes any gain above the answer margin.
    /// </summary>
    public sealed record AcceptanceModel(double Bias, double PartnerGain, double OwnGain, double Lopsided, double OwnPublicPoints, double[] Shapes)
    {
        /// <summary>
        /// The probability that a partner accepts, from both gains in utility units, our public victory points and the cards
        /// given and asked for
        /// </summary>
        public double Probability(double partnerGain, double ownGain, int ownPublicPoints, int given, int asked)
        {
            double partner = 100 * partnerGain, own = 100 * ownGain;
            double z = Bias + PartnerGain * partner + OwnGain * own + Lopsided * Math.Max(0, own - partner) + OwnPublicPoints * ownPublicPoints;
            if (given is >= 1 and <= 3 && asked is >= 1 and <= 3) z += Shapes[(given - 1) * 3 + asked - 1];
            return 1 / (1 + Math.Exp(-z));
        }

        /// <summary>
        /// The weights of one data set in fit_acceptance.py's output (by default the fit on all runs)
        /// </summary>
        public static AcceptanceModel Load(string path, string data = "all runs")
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty(data, out JsonElement set) || !set.TryGetProperty("weights", out JsonElement weights))
                throw new InvalidDataException($"{path} has no weights for \"{data}\".");
            double Weight(string name) => weights.TryGetProperty(name, out JsonElement w) ? w.GetDouble()
                : throw new InvalidDataException($"{path}: \"{data}\" has no weight \"{name}\".");
            return new AcceptanceModel(Weight("bias"), Weight("partner gain"), Weight("own gain"), Weight("own gain above the partner's"),
                Weight("own public points"), Enumerable.Range(0, 9).Select(i => Weight($"shape {i / 3 + 1}:{i % 3 + 1}")).ToArray());
        }
    }
}
