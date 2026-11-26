"""Ensemble of value nets in one ONNX file: the win chances (and placement distributions) of the members averaged per row,
returned as logits whose softmax is that mean, so the C# side reads the file like any value net.

Skipped when onnx or onnxruntime are not installed.
Run from the repository root:  python -m unittest discover -s Tests/Python -v
"""

import os
import sys
import tempfile
import unittest

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
sys.path.insert(0, os.path.join(REPO, "DatasetProcessing"))
sys.path.insert(0, os.path.join(REPO, "Agents", "Training"))

try:
    import numpy as np
    import onnx
    import onnxruntime as ort
    from onnx import TensorProto, helper, numpy_helper
    from ensemble_onnx import ensemble_models, max_difference
except ImportError as error:  # pragma: no cover - depends on the environment
    IMPORT_ERROR = error
else:
    IMPORT_ERROR = None

DIM = 6


def value_net(path, seed, dim=DIM, scale=1.0, placements=True, policy=False, opset=17):
    """A small value net like the export's: "state" [batch, dim] in, "logits" [batch, 4] and "placements" [batch, 4, 4] out.
    Every net uses the same node and initializer names, so an ensemble that doesn't keep them apart mixes up the weights"""
    rng = np.random.default_rng(seed)
    weights = {"W": rng.standard_normal((dim, 4)) * scale, "b": rng.standard_normal(4) * scale,
               "V": rng.standard_normal((dim, 16)) * scale, "shape": np.array([-1, 4, 4], dtype=np.int64)}
    nodes = [helper.make_node("MatMul", ["state", "W"], ["h"], name="matmul"),
             helper.make_node("Add", ["h", "b"], ["logits"], name="add")]
    outputs = [helper.make_tensor_value_info("logits", TensorProto.FLOAT, ["batch", 4])]
    if placements:
        nodes += [helper.make_node("MatMul", ["state", "V"], ["p"], name="matmul_p"),
                  helper.make_node("Reshape", ["p", "shape"], ["placements"], name="reshape")]
        outputs.append(helper.make_tensor_value_info("placements", TensorProto.FLOAT, ["batch", 4, 4]))
    if policy:
        nodes.append(helper.make_node("Identity", ["h"], ["policy_query"], name="query"))
        outputs.append(helper.make_tensor_value_info("policy_query", TensorProto.FLOAT, ["batch", 4]))
    initializers = [numpy_helper.from_array(value.astype(np.float32) if value.dtype != np.int64 else value, name)
                    for name, value in weights.items()]
    graph = helper.make_graph(nodes, "value_net", [helper.make_tensor_value_info("state", TensorProto.FLOAT, ["batch", dim])],
                              outputs, initializer=initializers)
    model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", opset)])
    model.ir_version = 8
    onnx.save(model, path)
    return weights


def softmax(x):
    e = np.exp(x - x.max(axis=-1, keepdims=True))
    return e / e.sum(axis=-1, keepdims=True)


def member_outputs(weights, states):
    """The member's logits and placement logits computed in numpy, from the weights value_net drew"""
    logits = states @ weights["W"] + weights["b"]
    placements = (states @ weights["V"]).reshape(-1, 4, 4)
    return logits, placements


@unittest.skipIf(IMPORT_ERROR is not None, f"onnx or onnxruntime missing: {IMPORT_ERROR}")
class EnsembleTest(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.rng = np.random.default_rng(1)

    def tearDown(self):
        self.dir.cleanup()

    def path(self, name):
        return os.path.join(self.dir.name, name)

    def nets(self, count, **kwargs):
        paths, weights = [], []
        for i in range(count):
            paths.append(self.path(f"net{i}.onnx"))
            weights.append(value_net(paths[-1], seed=10 + i, **kwargs))
        return paths, weights

    def run_ensemble(self, paths, states):
        out = self.path("ensemble.onnx")
        ensemble_models(paths, out)
        session = ort.InferenceSession(out, providers=["CPUExecutionProvider"])
        names = [o.name for o in session.get_outputs()]
        return dict(zip(names, session.run(names, {"state": states}))), session

    def test_two_nets_average_the_win_chances_per_row(self):
        paths, weights = self.nets(2)
        states = self.rng.standard_normal((7, DIM)).astype(np.float32)
        outputs, _ = self.run_ensemble(paths, states)
        members = [softmax(member_outputs(w, states)[0]) for w in weights]
        # The members differ, so a test that only one of them passes is meaningful
        self.assertGreater(np.abs(members[0] - members[1]).max(), 0.05)
        np.testing.assert_allclose(softmax(outputs["logits"]), (members[0] + members[1]) / 2, atol=1e-5)

    def test_three_nets_take_the_mean_of_three(self):
        paths, weights = self.nets(3)
        states = self.rng.standard_normal((5, DIM)).astype(np.float32)
        outputs, _ = self.run_ensemble(paths, states)
        mean = sum(softmax(member_outputs(w, states)[0]) for w in weights) / 3
        np.testing.assert_allclose(softmax(outputs["logits"]), mean, atol=1e-5)
        # The logits are the log of the mean, so the C# softmax returns it exactly (rows of probabilities that sum to 1)
        np.testing.assert_allclose(np.exp(outputs["logits"]).sum(axis=-1), 1.0, atol=1e-5)

    def test_placements_are_averaged_per_player_over_the_places(self):
        paths, weights = self.nets(2)
        states = self.rng.standard_normal((4, DIM)).astype(np.float32)
        outputs, _ = self.run_ensemble(paths, states)
        self.assertEqual((4, 4, 4), outputs["placements"].shape)
        mean = sum(softmax(member_outputs(w, states)[1]) for w in weights) / 2
        np.testing.assert_allclose(softmax(outputs["placements"]), mean, atol=1e-5)

    def test_extreme_logits_stay_finite(self):
        # Logits in the thousands: one member puts no weight on a seat at all, a naive log of the mean would give -inf
        paths, weights = self.nets(2, scale=400.0)
        states = self.rng.standard_normal((6, DIM)).astype(np.float32)
        outputs, _ = self.run_ensemble(paths, states)
        self.assertTrue(np.isfinite(outputs["logits"]).all())
        self.assertTrue(np.isfinite(outputs["placements"]).all())
        mean = sum(softmax(member_outputs(w, states)[0].astype(np.float64)) for w in weights) / 2
        np.testing.assert_allclose(softmax(outputs["logits"].astype(np.float64)), mean, atol=1e-5)

    def test_the_batch_dimension_stays_free(self):
        # DirectML fixes the dimension named "batch" (AddFreeDimensionOverrideByName), CUDA runs any batch size
        paths, _ = self.nets(2)
        out = self.path("ensemble.onnx")
        ensemble_models(paths, out)
        model = onnx.load(out)
        (state,) = model.graph.input
        self.assertEqual("state", state.name)
        self.assertEqual(["batch", DIM], [d.dim_param or d.dim_value for d in state.type.tensor_type.shape.dim])
        self.assertEqual(["logits", "placements"], [o.name for o in model.graph.output])
        for output in model.graph.output:
            self.assertEqual("batch", output.type.tensor_type.shape.dim[0].dim_param)
        session = ort.InferenceSession(out, providers=["CPUExecutionProvider"])
        for batch in (1, 33):
            states = self.rng.standard_normal((batch, DIM)).astype(np.float32)
            self.assertEqual((batch, 4), session.run(["logits"], {"state": states})[0].shape)

    def test_nets_without_placements_ensemble_their_logits_only(self):
        paths, weights = self.nets(2, placements=False)
        states = self.rng.standard_normal((3, DIM)).astype(np.float32)
        outputs, session = self.run_ensemble(paths, states)
        self.assertEqual(["logits"], [o.name for o in session.get_outputs()])
        mean = sum(softmax(member_outputs(w, states)[0]) for w in weights) / 2
        np.testing.assert_allclose(softmax(outputs["logits"]), mean, atol=1e-5)

    def test_the_parity_check_compares_with_the_members(self):
        paths, _ = self.nets(2)
        out = self.path("ensemble.onnx")
        ensemble_models(paths, out)
        self.assertLess(max_difference(out, paths, batch=9), 1e-5)
        # Against other members than its own it fails
        others = [self.path("other0.onnx"), self.path("other1.onnx")]
        value_net(others[0], seed=99)
        value_net(others[1], seed=98)
        self.assertGreater(max_difference(out, others, batch=9), 1e-2)

    def test_nets_that_dont_fit_together_are_refused(self):
        a, b = self.path("a.onnx"), self.path("b.onnx")
        value_net(a, seed=1)
        cases = {
            "one net": ([a], None),
            "other input size": ([a, b], dict(dim=DIM + 1)),
            "a policy head": ([a, b], dict(policy=True)),
            "other outputs": ([a, b], dict(placements=False)),
            "other opset": ([a, b], dict(opset=13)),
        }
        for label, (paths, other) in cases.items():
            with self.subTest(label):
                if other is not None:
                    value_net(b, seed=2, **other)
                with self.assertRaises(ValueError):
                    ensemble_models(paths, self.path("refused.onnx"))
                self.assertFalse(os.path.exists(self.path("refused.onnx")))
        # Two policy nets have the same outputs, their queries still can't be averaged into one readout
        value_net(a, seed=1, policy=True)
        value_net(b, seed=2, policy=True)
        with self.assertRaises(ValueError):
            ensemble_models([a, b], self.path("refused.onnx"))
        self.assertFalse(os.path.exists(self.path("refused.onnx")))


@unittest.skipIf(IMPORT_ERROR is not None, f"onnx or onnxruntime missing: {IMPORT_ERROR}")
class ExportedNetsTest(unittest.TestCase):
    """Two real exports of the state value net (same node names from the same code) in one ensemble"""

    def test_two_exported_value_nets(self):
        try:
            import torch
            from export_onnx import export_model
            from state_to_vector import FEATURE_DIM
            from state_value_net import StateValueNet
        except ImportError as error:  # pragma: no cover - depends on the environment
            self.skipTest(f"training dependencies missing: {error}")
        with tempfile.TemporaryDirectory() as directory:
            paths = []
            for seed in (0, 1):
                torch.manual_seed(seed)
                paths.append(os.path.join(directory, f"net{seed}.onnx"))
                export_model(StateValueNet(FEATURE_DIM).eval(), paths[-1], FEATURE_DIM)
            out = os.path.join(directory, "ensemble.onnx")
            ensemble_models(paths, out)
            self.assertLess(max_difference(out, paths, batch=16), 1e-5)
            states = np.random.default_rng(3).standard_normal((5, FEATURE_DIM)).astype(np.float32)
            members = [ort.InferenceSession(p, providers=["CPUExecutionProvider"]).run(["logits"], {"state": states})[0] for p in paths]
            self.assertGreater(np.abs(softmax(members[0]) - softmax(members[1])).max(), 1e-3)
            ensemble = ort.InferenceSession(out, providers=["CPUExecutionProvider"]).run(["logits"], {"state": states})[0]
            np.testing.assert_allclose(softmax(ensemble), (softmax(members[0]) + softmax(members[1])) / 2, atol=1e-5)


if __name__ == "__main__":
    unittest.main()
