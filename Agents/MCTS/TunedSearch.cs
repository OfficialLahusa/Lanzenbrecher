using Agents.Inference;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agents.MCTS
{
    /// <summary>
    /// The search settings an agent searches with: its exploration constant, prior temperature and first play reduction.
    /// Every call names its choice, nothing picks one by itself: "default" (the agent's own defaults) or a settings file
    /// tuned for one net (*.search.json, in Agents/Search, copied next to every program). The file names that net's SHA-256
    /// and is refused for any other net, so a copy of the net under another name gets it and another net never does.
    /// Agents.csproj names the choice of the seats of the client and the server next to the deployed net
    /// (StateValueNetSearch), the Open Seat Agent takes it with --search, the Arena's agents with search:.
    /// </summary>
    public sealed record TunedSearch(double Exploration, double PriorTemperature, double FirstPlayReduction)
    {
        /// <summary>
        /// The choice of the defaults, in place of a settings file
        /// </summary>
        public const string DefaultChoice = "default";

        /// <summary>
        /// The agent's own defaults (MCTSAgent)
        /// </summary>
        public static readonly TunedSearch Defaults = new(1.414, 1, 0.1);

        /// <summary>
        /// The choice the seats search with, set by StateValueNetSearch in Agents.csproj next to the deployed net
        /// </summary>
        public static readonly string DeployedChoice = typeof(TunedSearch).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "StateValueNetSearch").Value!;

        // Read when the first seat searches (the build checks the file names the deployed net, this checks the net file itself)
        private static readonly Lazy<TunedSearch> DeployedSettings = new(() => Choose(DeployedChoice, StateValueNet.DefaultModelPath));

        /// <summary>
        /// The settings the seats search with: DeployedChoice for the deployed net
        /// </summary>
        public static TunedSearch Deployed => DeployedSettings.Value;

        // The fields of a settings file: the net's SHA-256 and the three settings are required, its name and how the settings
        // were tuned only inform
        private const string NetField = "net", HashField = "net_sha256", ExplorationField = "exploration",
            TemperatureField = "prior_temperature", ReductionField = "first_play_reduction", TunedField = "tuned";
        private static readonly string[] Fields = [NetField, HashField, ExplorationField, TemperatureField, ReductionField, TunedField];

        /// <summary>
        /// The settings a call chose for the net in modelPath: the defaults for "default", else the settings file choice,
        /// which has to name that net's SHA-256. Relative paths are found where StateValueNet finds a net (next to the
        /// program). Anything amiss (no file, a field missing, misspelt or out of range, another net) is an ArgumentException.
        /// </summary>
        public static TunedSearch Choose(string choice, string modelPath)
        {
            if (choice == DefaultChoice) return Defaults;
            if (string.IsNullOrWhiteSpace(choice))
                throw new ArgumentException($"No search settings are named: give \"{DefaultChoice}\" or a settings file.");
            (TunedSearch settings, string tunedFor) = Load(choice);
            string net = StateValueNet.ResolveModelPath(modelPath);
            if (!File.Exists(net))
                throw new ArgumentException($"The net {modelPath} isn't there, so the search settings {Path.GetFileName(choice)} can't be checked against it.");
            string hash = SHA256Of(net);
            if (!string.Equals(hash, tunedFor, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"The search settings {Path.GetFileName(choice)} were tuned for the net {tunedFor[..12]}, not for {Path.GetFileName(modelPath)} ({hash[..12]}): "
                    + $"give \"{DefaultChoice}\" or the settings tuned for this net.");
            return settings;
        }

        /// <summary>
        /// A settings file's settings and the SHA-256 of the net they were tuned for
        /// </summary>
        public static (TunedSearch Settings, string NetSHA256) Load(string path)
        {
            string file = StateValueNet.ResolveModelPath(path), name = Path.GetFileName(path);
            if (!File.Exists(file)) throw new ArgumentException($"The search settings {path} aren't there.");
            JsonObject fields;
            try
            {
                fields = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new ArgumentException($"The search settings {name} are not a JSON object.");
            }
            catch (JsonException e)
            {
                throw new ArgumentException($"The search settings {name} are not valid JSON: {e.Message}");
            }
            // A misspelt field would leave its setting unset, so only the known ones are allowed
            if (fields.Select(field => field.Key).FirstOrDefault(key => !Fields.Contains(key)) is string unknown)
                throw new ArgumentException($"The search settings {name} have an unknown field \"{unknown}\" (known: {string.Join(", ", Fields)}).");

            double Number(string field, bool positive)
            {
                double value = fields[field] is JsonValue node && node.GetValueKind() == JsonValueKind.Number ? node.GetValue<double>()
                    : throw new ArgumentException($"The search settings {name} need {field} as a number.");
                if (!double.IsFinite(value) || positive && value <= 0)
                    throw new ArgumentException($"The search settings {name} have {field} {value.ToString(CultureInfo.InvariantCulture)}, which is not {(positive ? "above 0" : "a finite number")}.");
                return value;
            }
            string hash = fields[HashField] is JsonValue hashNode && hashNode.GetValueKind() == JsonValueKind.String ? hashNode.GetValue<string>() : "";
            if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
                throw new ArgumentException($"The search settings {name} need {HashField}, the SHA-256 of the net they were tuned for (64 hex digits).");
            return (new TunedSearch(Number(ExplorationField, true), Number(TemperatureField, true), Number(ReductionField, false)), hash);
        }

        /// <summary>
        /// The lower-case hex SHA-256 of a file
        /// </summary>
        public static string SHA256Of(string path)
        {
            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }

        /// <summary>
        /// Gives an agent the prior temperature and first play reduction. The exploration constant has to come with the
        /// agent's constructor (every new tree takes it from there), so an agent made with another one is refused.
        /// </summary>
        public MCTSAgent ApplyTo(MCTSAgent agent)
        {
            if (agent.ExplorationParameter != Exploration)
                throw new ArgumentException($"The agent was made with exploration {agent.ExplorationParameter.ToString(CultureInfo.InvariantCulture)}, the settings have {Exploration.ToString(CultureInfo.InvariantCulture)}.", nameof(agent));
            agent.PriorTemperature = PriorTemperature;
            agent.FirstPlayReduction = FirstPlayReduction;
            return agent;
        }

        /// <summary>
        /// As the Arena's agent options, e.g. c0.86209=pt2.06849=f0.14784
        /// </summary>
        public override string ToString() => string.Join("=", $"c{Number(Exploration)}", $"pt{Number(PriorTemperature)}", $"f{Number(FirstPlayReduction)}");

        private static string Number(double value) => value.ToString("0.#####", CultureInfo.InvariantCulture);
    }
}
