using Agents.Inference;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;

namespace Agents.MCTS
{
    /// <summary>
    /// The search settings a net plays best with: its exploration constant, prior temperature and first play reduction, by
    /// the SHA-256 of its file, so a copy under another name is known too. A net without an entry searches with the agent's
    /// own defaults. Applied where an agent plays for Lanzenbrecher (the seats of the client and the server, the Open Seat
    /// Agent), not in the Arena, whose duels compare nets at the options they are given, nor in self-play, where the search
    /// is part of the training recipe.
    /// </summary>
    public sealed record TunedSearch(double Exploration, double PriorTemperature, double FirstPlayReduction)
    {
        /// <summary>
        /// The agent's own defaults (MCTSAgent), for a net without tuned settings
        /// </summary>
        public static readonly TunedSearch Defaults = new(1.414, 1, 0.1);

        // By the lower-case SHA-256 of the net's file
        private static readonly Dictionary<string, TunedSearch> ByNet = new(StringComparer.OrdinalIgnoreCase)
        {
            // aru1cjq2: SPSA in mirror games at 800 iterations (Arena spsa, 14186 pairs, 2026-12-04), then against the
            // defaults +17 [+8, +25] at 800 and +13 [+1, +25] at 5k
            ["798e8bce4cfb7ea4cb140be2bff5c41ea6a425b8dd7a179eb2184ea79ed67207"] = new(0.86209, 2.06849, 0.14784),
        };

        // Hashes of the files already read, by full path (a net is read once per process)
        private static readonly ConcurrentDictionary<string, string> Hashes = new();

        /// <summary>
        /// The settings of the net with this SHA-256 (hex, any case)
        /// </summary>
        public static TunedSearch ForHash(string sha256) => ByNet.GetValueOrDefault(sha256, Defaults);

        /// <summary>
        /// The settings of the net in this file, a relative path found where StateValueNet finds it (the defaults if there is
        /// no file: the net then fails to load by itself)
        /// </summary>
        public static TunedSearch ForModel(string path)
        {
            string full = Path.GetFullPath(StateValueNet.ResolveModelPath(path));
            return File.Exists(full) ? ForHash(Hashes.GetOrAdd(full, Sha256Of)) : Defaults;
        }

        /// <summary>
        /// The settings of a loaded net, by the file it was loaded from
        /// </summary>
        public static TunedSearch For(StateValueNet net) => ForModel(net.ModelPath);

        /// <summary>
        /// The lower-case hex SHA-256 of a file
        /// </summary>
        internal static string Sha256Of(string path)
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
