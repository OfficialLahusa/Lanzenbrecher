"""The one-step dataset pipeline (DatasetProcessing/prepare_dataset.py): finding datasets at any depth, stopping on
unmatched samples and labels, taking vectors from chunks (not from chunks of an older encoding), reading the labels
with a thread pool and splitting by group.

Run from the repository root:  python -m unittest discover -s Tests/Python -v
"""

import glob
import json
import os
import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import numpy as np

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
sys.path.insert(0, os.path.join(REPO, "DatasetProcessing"))

import vectorize_indexed_dataset  # noqa: E402
from build_dataset_index import build_dataset_index, find_datasets  # noqa: E402
from prepare_dataset import main as prepare_dataset_main, prepare_dataset  # noqa: E402
from state_to_vector import BASE_FEATURE_DIM, FEATURE_DIM, yaml_to_numpy  # noqa: E402
from vectorize_indexed_dataset import vectorize_win_rates  # noqa: E402

FIXTURES = sorted(glob.glob(os.path.join(REPO, "Tests", "Fixtures", "Vectorizer", "*.yaml")))


def write_dataset(directory, matches, chunk_width=None):
    """A dataset of the fixture states: match m gets samples r<m>_s0.., labels with all win rates 1/4, optionally a vector chunk"""
    os.makedirs(os.path.join(directory, "input"))
    os.makedirs(os.path.join(directory, "output"))
    names, rows = [], []
    for match in range(matches):
        for sample in range(2):
            fixture = FIXTURES[(2 * match + sample) % len(FIXTURES)]
            name = f"r{match}_s{sample}"
            shutil.copy(fixture, os.path.join(directory, "input", name + ".yaml"))
            with open(os.path.join(directory, "output", name + ".txt"), "w") as file:
                file.write("0.25\n0.25\n0.25\n0.25\n")
            names.append(name)
            rows.append(yaml_to_numpy(fixture))

    if chunk_width is not None:
        os.makedirs(os.path.join(directory, "vectors"))
        np.stack(rows)[:, :chunk_width].astype("<f2").tofile(os.path.join(directory, "vectors", "w00_c0000.f16"))
        with open(os.path.join(directory, "vectors", "w00_c0000.txt"), "w") as file:
            file.write("".join(name + "\n" for name in names))
        with open(os.path.join(directory, "metadata.json"), "w") as file:
            json.dump({"feature_dim": chunk_width}, file)
    return names


class PrepareDatasetTest(unittest.TestCase):
    def setUp(self):
        if not FIXTURES:
            raise unittest.SkipTest("no vectorizer fixtures")
        self.root = tempfile.mkdtemp()
        self.base = os.path.join(self.root, "datasets")
        # A partial run with chunks of the base encoding (collected before the derived features) and an older dataset without chunks
        write_dataset(os.path.join(self.base, "v2", "part_00"), matches=4, chunk_width=BASE_FEATURE_DIM)
        write_dataset(os.path.join(self.base, "old"), matches=3)

    def tearDown(self):
        shutil.rmtree(self.root)

    def test_datasets_are_found_at_any_depth(self):
        self.assertEqual(["old", "v2/part_00"], find_datasets(self.base))

    def test_the_pipeline_vectorizes_and_splits_every_sample(self):
        output = os.path.join(self.root, "prepared")
        prepare_dataset(self.base, output, workers=1, test=0.25, val=0.25)

        states = np.load(os.path.join(output, "states.npy"))
        groups = np.load(os.path.join(output, "groups.npy"))
        self.assertEqual((14, FEATURE_DIM), states.shape)
        self.assertEqual(7, np.unique(groups).size)  # one group per match, matches of different datasets apart

        # Every row is the sample's vector, also where a chunk of the base encoding lies beside the YAML files
        with open(os.path.join(output, "dataset_index.csv")) as file:
            rows = [line.strip().split(",") for line in file.readlines()[1:]]
        for entry_idx, _, subdir_name, entry_name in rows:
            expected = yaml_to_numpy(os.path.join(self.base, subdir_name, "input", entry_name + ".yaml"))
            np.testing.assert_array_equal(expected, states[int(entry_idx)])

        # The splits cover every sample once and keep each match in one split
        splits = [np.load(os.path.join(output, f"idx_{name}.npy")) for name in ("train", "val", "test")]
        self.assertEqual(list(range(14)), sorted(np.concatenate(splits).tolist()))
        for a in range(3):
            for b in range(a + 1, 3):
                self.assertEqual(0, np.intersect1d(groups[splits[a]], groups[splits[b]]).size)

        # Without raw playout results the extra labels are missing (NaN), not made up
        self.assertTrue(np.isnan(np.load(os.path.join(output, "placements.npy"))).all())

    def test_unmatched_samples_and_labels_stop_the_index(self):
        os.remove(os.path.join(self.base, "old", "output", "r1_s0.txt"))
        with self.assertRaises(ValueError):
            build_dataset_index(self.base)
        self.assertEqual(13, len(build_dataset_index(self.base, allow_missing=True)))


class WithoutYamlTest(unittest.TestCase):
    """Parts copied without their YAML samples (input/): the vector chunks name the samples and hold their states"""

    def setUp(self):
        if not FIXTURES:
            raise unittest.SkipTest("no vectorizer fixtures")
        self.root = tempfile.mkdtemp()
        self.base = os.path.join(self.root, "datasets")
        # One part with YAML samples and one without (copied without input/), both with full-width chunks
        self.with_yaml = os.path.join(self.base, "v3", "part_00")
        self.without_yaml = os.path.join(self.base, "v3", "part_01")
        write_dataset(self.with_yaml, matches=3, chunk_width=FEATURE_DIM)
        self.names = write_dataset(self.without_yaml, matches=4, chunk_width=FEATURE_DIM)
        # The YAML of the second part stays aside, to check the states against it
        self.yaml_copy = os.path.join(self.root, "yaml_of_part_01")
        shutil.move(os.path.join(self.without_yaml, "input"), self.yaml_copy)

    def tearDown(self):
        shutil.rmtree(self.root)

    def test_a_part_without_yaml_is_found(self):
        self.assertEqual(["v3/part_00", "v3/part_01"], find_datasets(self.base))

    def test_a_part_without_yaml_or_chunks_is_no_dataset(self):
        shutil.rmtree(os.path.join(self.without_yaml, "vectors"))
        self.assertEqual(["v3/part_00"], find_datasets(self.base))

    def test_the_chunks_name_the_samples_in_the_order_the_yaml_would(self):
        index = build_dataset_index(self.base)
        part = [row[3] for row in index if row[2] == "v3/part_01"]
        self.assertEqual(sorted(self.names, key=lambda n: (int(n.split("_")[0][1:]), int(n.split("_")[1][1:]))), part)
        # The same part with its YAML back gives the same index
        shutil.move(self.yaml_copy, os.path.join(self.without_yaml, "input"))
        self.assertEqual(index, build_dataset_index(self.base))

    def test_every_state_comes_from_the_chunks(self):
        output = os.path.join(self.root, "prepared")
        prepare_dataset(self.base, output, workers=1, test=0.25, val=0.25)
        states = np.load(os.path.join(output, "states.npy"))
        self.assertEqual((14, FEATURE_DIM), states.shape)
        with open(os.path.join(output, "dataset_index.csv")) as file:
            rows = [line.strip().split(",") for line in file.readlines()[1:]]
        self.assertEqual(8, sum(1 for row in rows if row[2] == "v3/part_01"))
        for entry_idx, _, subdir_name, entry_name in rows:
            yaml_dir = self.yaml_copy if subdir_name == "v3/part_01" else os.path.join(self.base, subdir_name, "input")
            np.testing.assert_array_equal(yaml_to_numpy(os.path.join(yaml_dir, entry_name + ".yaml")), states[int(entry_idx)])

    def test_unmatched_chunk_rows_and_labels_stop_the_index(self):
        # A label without a chunk row
        with open(os.path.join(self.without_yaml, "output", "r9_s0.txt"), "w") as file:
            file.write("0.25\n0.25\n0.25\n0.25\n")
        with self.assertRaises(ValueError):
            build_dataset_index(self.base)
        self.assertEqual(14, len(build_dataset_index(self.base, allow_missing=True)))
        # A chunk row without a label
        os.remove(os.path.join(self.without_yaml, "output", "r9_s0.txt"))
        os.remove(os.path.join(self.without_yaml, "output", "r2_s1.txt"))
        with self.assertRaises(ValueError):
            build_dataset_index(self.base)
        index = build_dataset_index(self.base, allow_missing=True)
        self.assertEqual(13, len(index))
        self.assertNotIn("r2_s1", [row[3] for row in index if row[2] == "v3/part_01"])

    def split_chunk(self, duplicate=False):
        """Splits the part's chunk into two files (as the collector's workers write them), optionally repeating a name"""
        vectors = os.path.join(self.without_yaml, "vectors")
        rows = np.fromfile(os.path.join(vectors, "w00_c0000.f16"), dtype="<f2").reshape(-1, FEATURE_DIM)
        with open(os.path.join(vectors, "w00_c0000.txt")) as file:
            names = [line.strip() for line in file if line.strip()]
        rows[:3].tofile(os.path.join(vectors, "w00_c0000.f16"))
        rows[3:].tofile(os.path.join(vectors, "w01_c0000.f16"))
        with open(os.path.join(vectors, "w00_c0000.txt"), "w") as file:
            file.write("".join(n + "\n" for n in names[:3]))
        second = names[3:]
        if duplicate:
            second[0] = names[0]
        with open(os.path.join(vectors, "w01_c0000.txt"), "w") as file:
            file.write("".join(n + "\n" for n in second))

    def test_names_from_every_chunk_file(self):
        self.split_chunk()
        index = build_dataset_index(self.base)
        self.assertEqual(sorted(self.names), sorted(row[3] for row in index if row[2] == "v3/part_01"))

    def test_a_name_in_two_chunks_stops_the_index(self):
        self.split_chunk(duplicate=True)
        with self.assertRaises(ValueError):
            build_dataset_index(self.base, allow_missing=True)

    def test_chunks_of_another_layout_without_yaml_stop_the_index(self):
        with open(os.path.join(self.without_yaml, "metadata.json"), "w") as file:
            json.dump({"feature_dim": FEATURE_DIM + 7}, file)
        with self.assertRaises(ValueError):
            build_dataset_index(self.base)

    def test_chunks_of_the_base_encoding_without_yaml_stop_the_index_too(self):
        # The current encoding holds the ports, which the base features don't have
        with open(os.path.join(self.without_yaml, "metadata.json"), "w") as file:
            json.dump({"feature_dim": BASE_FEATURE_DIM}, file)
        with self.assertRaises(ValueError):
            build_dataset_index(self.base)


class LabelThreadsTest(unittest.TestCase):
    """Reading the TXT labels with a thread pool (--label-threads): the same win_rates.npy as reading them one by one, in
    blocks whose last one is partial, with every label written to its own index entry's row"""

    def setUp(self):
        if not FIXTURES:
            raise unittest.SkipTest("no vectorizer fixtures")
        self.root = tempfile.mkdtemp()
        self.base = os.path.join(self.root, "datasets")
        for part, matches in (("part_00", 5), ("part_01", 4), ("part_02", 3)):
            write_dataset(os.path.join(self.base, "v3", part), matches=matches, chunk_width=FEATURE_DIM)
        # Every label distinct, in every column (multiples of 1/64, exact in float16), so a label in the wrong row or a
        # shifted column shows
        self.expected = {}
        for k, path in enumerate(sorted(glob.glob(os.path.join(self.base, "v3", "part_*", "output", "*.txt")))):
            values = [(k * 4 + column) / 64 for column in range(4)]
            with open(path, "w") as file:
                file.write("".join(f"{value!r}\n" for value in values))
            part, name = path.split(os.sep)[-3], os.path.splitext(os.path.basename(path))[0]
            self.expected["v3/" + part, name] = np.array(values, dtype=np.float16)
        # The index in reverse order: entry_idx no longer equals the position in the list
        self.index = build_dataset_index(self.base)[::-1]
        self.assertEqual(24, len(self.index))

    def tearDown(self):
        shutil.rmtree(self.root)

    def win_rates(self, threads, block):
        output = os.path.join(self.root, f"out-{threads}-{block}")
        os.makedirs(output, exist_ok=True)
        vectorize_win_rates(Path(self.base), self.index, output_dir=Path(output), threads=threads, block=block)
        return np.load(os.path.join(output, "win_rates.npy"))

    def test_threaded_labels_equal_the_serial_ones_and_the_files(self):
        expected = np.zeros((24, 4), dtype=np.float16)
        for entry_idx, _, subdir_name, entry_name in self.index:
            expected[entry_idx] = self.expected[subdir_name, entry_name]
        # Blocks of 5 leave a partial last block (24 = 4 * 5 + 4), blocks of 1 and of more than the index too
        real_pool = vectorize_indexed_dataset.ThreadPoolExecutor
        for threads, block in ((1, 5), (4, 5), (3, 1), (4, 100)):
            pools = []
            with mock.patch("vectorize_indexed_dataset.ThreadPoolExecutor", lambda max_workers: pools.append(max_workers) or real_pool(max_workers)):
                np.testing.assert_array_equal(expected, self.win_rates(threads, block), err_msg=f"{threads} threads, blocks of {block}")
            # A pool of that many threads reads them, none with one thread
            self.assertEqual([threads] if threads > 1 else [], pools)

    def test_a_bad_or_missing_label_stops_threaded_and_serial(self):
        entry_idx, _, subdir_name, entry_name = self.index[17]
        label = os.path.join(self.base, subdir_name, "output", entry_name + ".txt")
        # Three values don't fit the row, one would spread over all four seats and five would be cut: each stops
        for text in ("0.25\n0.25\n0.25\n", "0.6\n", "0.2\n0.2\n0.2\n0.2\n0.2\n"):
            with open(label, "w") as file:
                file.write(text)
            for threads in (1, 4):
                with self.assertRaises(ValueError, msg=f"{threads} threads, label {text!r}"):
                    self.win_rates(threads, 5)
        os.remove(label)
        for threads in (1, 4):
            with self.assertRaises(FileNotFoundError, msg=f"{threads} threads"):
                self.win_rates(threads, 5)

    def test_the_option_reaches_the_labels(self):
        # prepare_dataset.py --label-threads goes to the label reading (the default reads with a pool of 16), and the
        # prepared labels are the files' either way
        calls = []
        real = vectorize_indexed_dataset.vectorize_win_rates

        def spy(*args, **kwargs):
            calls.append(kwargs.get("threads"))
            return real(*args, **kwargs)
        with mock.patch("vectorize_indexed_dataset.vectorize_win_rates", spy):
            for argv, threads in (([], 16), (["--label-threads", "3"], 3)):
                output = os.path.join(self.root, f"prepared-{threads}")
                self.assertEqual(0, prepare_dataset_main([self.base, output, "--workers", "1", "--test", "0.25", "--val", "0.25"] + argv))
                self.assertEqual(threads, calls[-1], argv)
                win_rates = np.load(os.path.join(output, "win_rates.npy"))
                with open(os.path.join(output, "dataset_index.csv")) as file:
                    rows = [line.strip().split(",") for line in file.readlines()[1:]]
                for entry_idx, _, subdir_name, entry_name in rows:
                    np.testing.assert_array_equal(self.expected[subdir_name, entry_name], win_rates[int(entry_idx)])


if __name__ == "__main__":
    unittest.main()
