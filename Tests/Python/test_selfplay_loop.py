"""The self-play loop's evaluation command (run without a shell, so the paths filled into it can't add arguments or commands)
and each generation's training data (a window of the newest generations, which prefilled data from elsewhere can start).

Run from the repository root:  python -m unittest discover -s Tests/Python -v
"""

import importlib.util
import os
import sys
import unittest

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
sys.path.insert(0, os.path.join(REPO, "Agents", "Training"))

from selfplay_loop import DEFAULT_TRAIN_ARGS, checkpoint_loss, clearly_worse, command_arguments, convert_command, gate, pending_evaluation, training_data  # noqa: E402

TEMPLATE = ('"D:/Some Dir/Arena.exe" mirror --challenger "NEW={new}" --baseline "OLD={old}" --name {name} '
            '--iterations 5000 --sprt 0 40')


class CommandArgumentsTest(unittest.TestCase):
    def test_quoted_parts_stay_one_argument(self):
        args = command_arguments(TEMPLATE, new="C:/nets/new.onnx", old="C:/nets/old.onnx", name="loop_g003")
        self.assertEqual(args[:3], ["D:/Some Dir/Arena.exe", "mirror", "--challenger"])
        self.assertEqual(args[3], "NEW=C:/nets/new.onnx")
        self.assertEqual(args[5], "OLD=C:/nets/old.onnx")
        self.assertEqual(args[6:8], ["--name", "loop_g003"])

    def test_filled_in_paths_cannot_add_arguments_or_commands(self):
        args = command_arguments(TEMPLATE, new="C:/a b/x;calc & y.onnx", old="C:/o\" --evil.onnx", name="n")
        self.assertEqual(args[3], "NEW=C:/a b/x;calc & y.onnx")
        self.assertEqual(args[5], "OLD=C:/o\" --evil.onnx")
        self.assertEqual(len(args), len(command_arguments(TEMPLATE, new="a", old="b", name="n")))


class ConvertCommandTest(unittest.TestCase):
    def test_the_convert_options_follow_the_run_and_its_target_lambda(self):
        command = convert_command("python", "loop/gen001/run", "loop/gen001/prepared", 0.5, "--policy-target gumbel --c-scale 0.05")
        self.assertEqual(command[0], "python")
        self.assertTrue(command[1].endswith(os.path.join("DatasetProcessing", "selfplay_to_dataset.py")))
        self.assertEqual(command[2:], ["loop/gen001/run", "--output", "loop/gen001/prepared", "--target-lambda", "0.5",
                                       "--policy-target", "gumbel", "--c-scale", "0.05"])
        # Without options the loop converts as before: visit targets
        self.assertEqual(convert_command("python", "r", "p", 0.8, "")[2:], ["r", "--output", "p", "--target-lambda", "0.8"])


@unittest.skipUnless(all(importlib.util.find_spec(name) for name in ("torch", "lightning")), "needs torch and lightning")
class DefaultTrainArgsTest(unittest.TestCase):
    def test_the_defaults_train_the_architecture_of_the_deployed_net(self):
        # The loop goes on from a checkpoint, and train.py refuses one of another architecture (check_init_keys)
        from train import build_parser
        args = build_parser().parse_args(DEFAULT_TRAIN_ARGS.split())
        self.assertTrue(args.structured)
        self.assertTrue(args.absolute_seats)
        self.assertEqual("32,16,8,128", args.blocks)
        self.assertEqual("", args.encoder_extras)
        self.assertTrue(args.normalize_inputs)
        self.assertGreater(args.policy_weight, 0)
        self.assertGreater(args.placement_weight, 0)


def split(specs):
    """The data specs as (directory, share) pairs"""
    return [(spec.rsplit("@", 1)[0], float(spec.rsplit("@", 1)[1])) for spec in specs]


class TrainingDataTest(unittest.TestCase):
    PREFILL = [f"old/p{i}" for i in range(1, 11)]
    V2 = ["v2@0.1"]

    def test_without_prefill_the_window_holds_the_newest_generations_newest_first(self):
        prepared = [f"loop/g{i}" for i in range(1, 7)]
        data = split(training_data(prepared, [], 4, ["v2@0.4"]))
        self.assertEqual([d for d, _ in data], ["loop/g6", "loop/g5", "loop/g4", "loop/g3", "v2"])
        for _, share in data[:4]:
            self.assertAlmostEqual(share, 0.15)
        self.assertAlmostEqual(sum(share for _, share in data), 1.0)

    def test_prefilled_data_fills_the_window_behind_the_loops_own_generations(self):
        # Generation 1: its own data first (the validation runs on it), then the prefill from the newest to the oldest
        data = split(training_data(["loop/g1"], self.PREFILL, 12, self.V2))
        self.assertEqual([d for d, _ in data], ["loop/g1"] + self.PREFILL[::-1] + ["v2"])
        for _, share in data[:11]:
            self.assertAlmostEqual(share, 0.9 / 11)
        self.assertAlmostEqual(sum(share for _, share in data), 1.0)

    def test_the_oldest_prefill_leaves_first_and_none_is_left_once_the_window_is_the_loops_own(self):
        prepared = [f"loop/g{i}" for i in range(1, 5)]
        data = split(training_data(prepared, self.PREFILL, 12, self.V2))
        dirs = [d for d, _ in data]
        self.assertEqual(dirs[:4], ["loop/g4", "loop/g3", "loop/g2", "loop/g1"])
        self.assertEqual(dirs[4:12], self.PREFILL[:1:-1])
        self.assertNotIn("old/p1", dirs)
        self.assertNotIn("old/p2", dirs)
        for _, share in data[:12]:
            self.assertAlmostEqual(share, 0.9 / 12)

        prepared = [f"loop/g{i}" for i in range(1, 15)]
        dirs = [d for d, _ in split(training_data(prepared, self.PREFILL, 12, self.V2))]
        self.assertEqual(dirs, [f"loop/g{i}" for i in range(14, 2, -1)] + ["v2"])

    def test_the_extra_data_keep_their_shares(self):
        data = training_data(["loop/g1"], self.PREFILL[:2], 4, ["v2@0.1", "loop3/g6@0.05"])
        self.assertEqual(data[-2:], ["v2@0.1", "loop3/g6@0.05"])
        self.assertAlmostEqual(sum(share for _, share in split(data[:3])), 0.85)


class ClearlyWorseTest(unittest.TestCase):
    def test_only_an_interval_entirely_below_zero_counts(self):
        self.assertTrue(clearly_worse("... -147 Elo [-273, -50] ..."))
        self.assertFalse(clearly_worse("... -14 Elo [-56, +28] ..."))
        self.assertFalse(clearly_worse("no output"))


LINE = "10:31 all games played: 1200 games 606:594 | 600 pairs: won twice 123:117, split 360 | {elo} Elo [{lo}, {hi}] | SPRT [0, +1] LLR +0.04"


class CheckpointLossTest(unittest.TestCase):
    def test_the_loss_is_read_from_the_checkpoints_name_whichever_loss_training_monitored(self):
        self.assertEqual(checkpoint_loss("epoch=0-step=977-val_loss=0.240265.ckpt"), "0.240265")
        # train.py --monitor val_total_loss names the checkpoint after that loss
        self.assertEqual(checkpoint_loss("epoch=9-step=9770-val_total_loss=2.494347.ckpt"), "2.494347")
        self.assertIsNone(checkpoint_loss("last.ckpt"))


class GateTest(unittest.TestCase):
    def test_a_finished_duel_passes_unless_clearly_worse(self):
        # The Arena's exit codes: 0 open, 10 H1 accepted, 11 H0 accepted
        for code in (0, 10, 11):
            self.assertEqual(gate(code, LINE.format(elo="+3", lo="-14", hi="+21")), "passed")
            self.assertEqual(gate(code, LINE.format(elo="-45", lo="-84", hi="-8")), "worse")

    def test_a_failed_or_empty_evaluation_fails_the_gate(self):
        # A crash, no completed pair (exit code 2) or a last line without an interval measured nothing
        self.assertEqual(gate(2, LINE.format(elo="+3", lo="-14", hi="+21")), "failed")
        self.assertEqual(gate(1, LINE.format(elo="-45", lo="-84", hi="-8")), "failed")
        self.assertEqual(gate(-9, "Killed"), "failed")
        self.assertEqual(gate(0, "all games played: 0 games 0:0"), "failed")
        self.assertEqual(gate(0, "no output"), "failed")


class Args:
    def __init__(self, eval_command="arena {new} {old} {name}", eval_every=3, anchor_every=3):
        self.eval_command, self.eval_every, self.anchor_every = eval_command, eval_every, anchor_every


class PendingEvaluationTest(unittest.TestCase):
    def test_a_generation_due_for_evaluation_without_its_results_is_pending(self):
        args = Args()
        self.assertTrue(pending_evaluation({"generation": 3, "model": "g3.onnx"}, args))
        self.assertTrue(pending_evaluation({"generation": 3, "model": "g3.onnx", "eval": {}}, args))
        self.assertTrue(pending_evaluation({"generation": 6, "model": "g6.onnx", "anchor": {}}, args))
        self.assertFalse(pending_evaluation({"generation": 3, "model": "g3.onnx", "eval": {}, "anchor": {}}, args))

    def test_nothing_is_pending_before_the_net_or_off_the_schedule(self):
        args = Args()
        self.assertFalse(pending_evaluation({"generation": 3}, args))
        self.assertFalse(pending_evaluation({"generation": 4, "model": "g4.onnx"}, args))
        self.assertFalse(pending_evaluation({"generation": 3, "model": "g3.onnx"}, Args(eval_command=None)))
        # Without anchors only the evaluation is due
        self.assertFalse(pending_evaluation({"generation": 3, "model": "g3.onnx", "eval": {}}, Args(anchor_every=0)))
        self.assertTrue(pending_evaluation({"generation": 4, "model": "g4.onnx"}, Args(eval_every=2, anchor_every=0)))

    def test_evaluations_and_anchors_keep_their_own_schedules(self):
        args = Args(eval_every=2, anchor_every=3)
        # Generation 3 only owes its anchor duel, generation 4 only its evaluation
        self.assertTrue(pending_evaluation({"generation": 3, "model": "g3.onnx"}, args))
        self.assertTrue(pending_evaluation({"generation": 3, "model": "g3.onnx", "eval": {}}, args))
        self.assertFalse(pending_evaluation({"generation": 3, "model": "g3.onnx", "anchor": {}}, args))
        self.assertFalse(pending_evaluation({"generation": 4, "model": "g4.onnx", "eval": {}}, args))
        self.assertTrue(pending_evaluation({"generation": 4, "model": "g4.onnx", "anchor": {}}, args))


if __name__ == "__main__":
    unittest.main()
