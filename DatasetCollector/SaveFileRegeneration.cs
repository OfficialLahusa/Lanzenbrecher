using Agents;
using Microsoft.Win32.SafeHandles;
using System.Globalization;
using System.Text.Json;

namespace DatasetCollector
{
    /// <summary>
    /// Rebuilds the save files (input/*.yaml) of a dataset or part collected with --no-yaml, or copied without them, from its
    /// metadata.json alone: the run seed, the match range and the settings that decide the samples. Every match is played
    /// again from its seed and its samples and sibling groups drawn again (DatasetCollector.SampleMatch, as during the
    /// collection), and every entry with a label gets the text the collection writes (DatasetCollector.SaveFileText), after
    /// its replayed state is checked feature by feature against its row in the part's vector chunks. A replay that differs
    /// stops the run, so a file is only ever written for a state the collection stored. The files go to input.partial first
    /// and become input/ once all of them are there.
    /// </summary>
    public static class SaveFileRegeneration
    {
        public static int Run(string datasetDirectory, int threads, TextWriter log)
        {
            string input = Path.Combine(datasetDirectory, "input");
            if (Directory.Exists(input) && Directory.EnumerateFileSystemEntries(input).Any())
                throw new InvalidOperationException($"\"{input}\" holds save files already, nothing is overwritten.");

            CollectorSettings settings = SettingsOf(datasetDirectory);

            // The entries the collection wrote: those with a label (a sample without a finished playout has none)
            HashSet<string> labeled = Directory.EnumerateFiles(Path.Combine(datasetDirectory, "output"), "*.txt")
                .Select(path => Path.GetFileNameWithoutExtension(path)).ToHashSet();
            using StoredRows rows = new(Path.Combine(datasetDirectory, "vectors"));
            log.WriteLine($"Rebuilding the save files of {labeled.Count} entries in {settings.Matches} matches (from {settings.FirstMatch}, seed {settings.Seed}) with {threads} threads");

            string partial = input + ".partial";
            if (Directory.Exists(partial)) Directory.Delete(partial, recursive: true);
            Directory.CreateDirectory(partial);
            int written = 0;
            try
            {
                Parallel.For(settings.FirstMatch, settings.FirstMatch + settings.Matches, new ParallelOptions { MaxDegreeOfParallelism = threads }, matchIdx =>
                {
                    foreach ((string name, string text) in SaveFilesOf(matchIdx, settings, labeled, rows))
                    {
                        File.WriteAllText(Path.Combine(partial, name + ".yaml"), text);
                        Interlocked.Increment(ref written);
                    }
                });
                if (written != labeled.Count)
                    throw new InvalidOperationException($"{written} save files rebuilt for {labeled.Count} labels: the labels name entries the replay doesn't sample.");
            }
            catch (AggregateException e) when (e.InnerExceptions.Count > 0)
            {
                Directory.Delete(partial, recursive: true);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
                throw;
            }
            catch
            {
                Directory.Delete(partial, recursive: true);
                throw;
            }

            if (Directory.Exists(input)) Directory.Delete(input);
            Directory.Move(partial, input);
            log.WriteLine($"{written} save files written to {input}");
            return written;
        }

        /// <summary>
        /// The save files of a match's labeled entries, in the order the collection writes them: each sample, then its siblings
        /// </summary>
        private static List<(string name, string text)> SaveFilesOf(int matchIdx, CollectorSettings settings, HashSet<string> labeled, StoredRows rows)
        {
            DatasetCollector.MatchSamples samples = DatasetCollector.SampleMatch(matchIdx, settings);
            MatchSaveFiles saveFiles = new(samples.PlayedActions);
            List<(string name, string text)> files = [];

            for (int sampleIdx = 0; sampleIdx < samples.States.Count; sampleIdx++)
            {
                (Common.GameState state, int position) = samples.States[sampleIdx];
                string name = $"r{matchIdx}_s{sampleIdx}";
                bool rootWritten = labeled.Contains(name);
                if (rootWritten)
                {
                    rows.Check(name, state);
                    files.Add((name, DatasetCollector.SaveFileText(state, position, null, null, saveFiles)));
                }

                // Siblings reference their root's file for the history before their move, if the root has one
                if (!samples.Groups.TryGetValue(sampleIdx, out List<DatasetCollector.Sibling>? siblings)) continue;
                for (int siblingIdx = 0; siblingIdx < siblings.Count; siblingIdx++)
                {
                    string siblingName = $"{name}_c{siblingIdx}";
                    if (!labeled.Contains(siblingName)) continue;
                    DatasetCollector.Sibling sibling = siblings[siblingIdx];
                    rows.Check(siblingName, sibling.State);
                    files.Add((siblingName, DatasetCollector.SaveFileText(sibling.State, position, sibling.Move, rootWritten ? name + ".yaml" : null, saveFiles)));
                }
            }
            return files;
        }

        /// <summary>
        /// The settings that decide a part's matches and samples, from its metadata.json
        /// </summary>
        internal static CollectorSettings SettingsOf(string datasetDirectory)
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(datasetDirectory, "metadata.json")));
            JsonElement root = document.RootElement;
            JsonElement settings = root.GetProperty("settings");
            JsonElement agents = settings.GetProperty("agents");
            int featureDim = root.GetProperty("feature_dim").GetInt32();
            if (featureDim != StateVectorizer.FeatureDim)
                throw new InvalidOperationException($"The part's vectors have {featureDim} features, this build's {StateVectorizer.FeatureDim}: it can't check the replayed states.");

            return new CollectorSettings
            {
                Seed = ulong.Parse(root.GetProperty("seed").GetString()!, CultureInfo.InvariantCulture),
                FirstMatch = settings.TryGetProperty("first_match", out JsonElement first) ? first.GetInt32() : 0,
                Matches = settings.GetProperty("matches").GetInt32(),
                SamplesPerMatch = settings.GetProperty("samples_per_match").GetInt32(),
                PlayoutsPerSample = settings.GetProperty("playouts_per_sample").GetInt32(),
                SiblingGroupsPerMatch = settings.GetProperty("sibling_groups_per_match").GetInt32(),
                SiblingsPerGroup = settings.GetProperty("siblings_per_group").GetInt32(),
                CenterDesert = settings.GetProperty("center_desert").GetBoolean(),
                Agents = new AgentMix(agents.GetProperty("random").GetDouble(), agents.GetProperty("simple").GetDouble(), agents.GetProperty("builder").GetDouble(),
                    agents.GetProperty("min_exploration").GetDouble(), agents.GetProperty("max_exploration").GetDouble()),
            };
        }

        /// <summary>
        /// The rows of a part's vector chunks by entry name, read on demand from the chunk files
        /// </summary>
        private sealed class StoredRows : IDisposable
        {
            private readonly Dictionary<string, (SafeFileHandle file, long row)> _rows = [];
            private readonly List<SafeFileHandle> _files = [];

            public StoredRows(string vectorDirectory)
            {
                foreach (string dataPath in Directory.GetFiles(vectorDirectory, "*.f16").Order())
                {
                    SafeFileHandle file = File.OpenHandle(dataPath);
                    _files.Add(file);
                    string[] names = File.ReadAllLines(Path.ChangeExtension(dataPath, ".txt")).Where(line => line.Length > 0).ToArray();
                    for (int row = 0; row < names.Length; row++)
                    {
                        if (!_rows.TryAdd(names[row], (file, row)))
                            throw new InvalidOperationException($"\"{names[row]}\" appears in more than one vector chunk of \"{vectorDirectory}\".");
                    }
                }
            }

            /// <summary>
            /// Throws unless the entry has a stored row equal to the state's vector
            /// </summary>
            public void Check(string name, Common.GameState state)
            {
                if (!_rows.TryGetValue(name, out (SafeFileHandle file, long row) stored))
                    throw new InvalidOperationException($"{name} has a label but no row in the vector chunks.");
                float[] full = new float[StateVectorizer.FeatureDim];
                byte[] buffer = new byte[StateVectorizer.FeatureDim * sizeof(ushort)];
                ViewRegeneration.CheckStoredRow(state, name, stored.row, stored.file, 0, full, buffer);
            }

            public void Dispose()
            {
                foreach (SafeFileHandle file in _files) file.Dispose();
            }
        }
    }
}
