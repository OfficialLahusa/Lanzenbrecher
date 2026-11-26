"""
Combines several value nets into one ONNX file that the search reads like any value net: every member runs on the same
"state" row, and each output ("logits", the win chances of the four seats, and "placements", each player's distribution
over the four places, where the members have it) becomes the mean of the members' probabilities, returned as their log.
The C# side takes the softmax of each row, which gives back exactly that mean. The log of the mean is computed from the
members' log-softmax with the largest one taken out first, so a member that rules out a seat entirely keeps it finite.

Only value nets: a policy head's queries can't be averaged into one readout. The members must take the same input (the
same feature count) and have the same outputs and opset. Each member's nodes and weights get their own prefix, so
exports of the same code (with the same names inside) stay apart. After writing, the file is checked against the members
on random rows, like export_onnx.py checks its exports.

Usage (from Agents/Training):
  python ensemble_onnx.py --out ENSEMBLE.onnx NET.onnx NET.onnx [NET.onnx ...]
"""

import argparse
import hashlib
import math
import os

import numpy as np
import onnx
import onnxruntime as ort
from onnx import TensorProto, compose, helper, numpy_helper

import runlog

# The outputs that are averaged, in this order (the C# side reads them by name)
AVERAGED = ("logits", "placements")


def _graph_inputs(model):
    # The real inputs, without initializers that older exports also list as inputs
    initializers = {init.name for init in model.graph.initializer}
    return [i for i in model.graph.input if i.name not in initializers]


def _shape(value_info):
    return [d.dim_param or d.dim_value for d in value_info.type.tensor_type.shape.dim]


def _check_members(paths, models):
    """Raises ValueError unless the members are value nets that fit into one ensemble"""
    if len(models) < 2:
        raise ValueError("An ensemble needs at least two nets.")
    first_inputs, first_outputs = _graph_inputs(models[0]), [o.name for o in models[0].graph.output]
    opsets = {(o.domain or "", o.version) for o in models[0].opset_import}
    for path, model in zip(paths, models):
        inputs, outputs = _graph_inputs(model), [o.name for o in model.graph.output]
        if [i.name for i in inputs] != ["state"]:
            raise ValueError(f"{path} takes {[i.name for i in inputs]}, a value net takes only \"state\".")
        if inputs[0].type.tensor_type.elem_type != TensorProto.FLOAT:
            raise ValueError(f"{path} takes another input type than float.")
        # The feature count decides the layout the C# side vectorizes for (StateVectorizer.For)
        if _shape(inputs[0])[1:] != _shape(first_inputs[0])[1:]:
            raise ValueError(f"{path} takes {_shape(inputs[0])[1:]} features, {paths[0]} {_shape(first_inputs[0])[1:]}.")
        unknown = [name for name in outputs if name not in AVERAGED]
        if unknown:
            raise ValueError(f"{path} has the outputs {unknown}: only value nets (logits, placements) go into an ensemble.")
        if "logits" not in outputs:
            raise ValueError(f"{path} has no \"logits\".")
        if outputs != first_outputs:
            raise ValueError(f"{path} has the outputs {outputs}, {paths[0]} {first_outputs}.")
        for name in outputs:
            shape = _shape(next(o for o in model.graph.output if o.name == name))
            first = _shape(next(o for o in models[0].graph.output if o.name == name))
            if shape[1:] != first[1:]:
                raise ValueError(f"{path}'s {name} has the shape {shape}, {paths[0]}'s {first}.")
        # Under another opset the same node can mean something else
        if {(o.domain or "", o.version) for o in model.opset_import} != opsets:
            raise ValueError(f"{path} has other opsets than {paths[0]}.")


def _log_mean_softmax(nodes, initializers, sources, target):
    """Nodes that write log(mean of softmax(source) over the sources) along the last axis to target: the log-softmax of
    each source, the largest of them per value taken out, the log of the sum of the rest's exponentials, minus log(count)"""
    count = len(sources)
    logp = [f"{target}__logp{i}" for i in range(count)]
    for source, name in zip(sources, logp):
        nodes.append(helper.make_node("LogSoftmax", [source], [name], axis=-1, name=f"{name}__node"))
    # The largest log-probability per value, so every exponential below is at most 1 and one of them is exactly 1
    top = f"{target}__max"
    nodes.append(helper.make_node("Max", logp, [top], name=f"{top}__node"))
    exps = []
    for name in logp:
        nodes.append(helper.make_node("Sub", [name, top], [f"{name}__shifted"], name=f"{name}__sub"))
        nodes.append(helper.make_node("Exp", [f"{name}__shifted"], [f"{name}__exp"], name=f"{name}__exp_node"))
        exps.append(f"{name}__exp")
    # The sum is at least 1, so its log is finite
    nodes.append(helper.make_node("Sum", exps, [f"{target}__sum"], name=f"{target}__sum_node"))
    nodes.append(helper.make_node("Log", [f"{target}__sum"], [f"{target}__log"], name=f"{target}__log_node"))
    nodes.append(helper.make_node("Add", [top, f"{target}__log"], [f"{target}__total"], name=f"{target}__add"))
    log_count = f"{target}__log_count"
    initializers.append(numpy_helper.from_array(np.array(math.log(count), dtype=np.float32), log_count))
    nodes.append(helper.make_node("Sub", [f"{target}__total", log_count], [target], name=f"{target}__mean"))


def sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as file:
        for block in iter(lambda: file.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def ensemble_models(paths, out_path):
    """Writes the ensemble of the value nets at paths to out_path and returns it as an onnx.ModelProto"""
    models = [onnx.load(path) for path in paths]
    _check_members(paths, models)
    first = models[0]
    outputs = [o.name for o in first.graph.output]

    nodes, initializers, sparse, value_infos = [], [], [], []
    for i, model in enumerate(models):
        # Every name of the member (nodes, edges, weights, its input and outputs) under its own prefix
        prefix = f"net{i}__"
        graph = compose.add_prefix(model, prefix=prefix).graph
        # The shared input row goes into each member's renamed input
        nodes.append(helper.make_node("Identity", ["state"], [f"{prefix}state"], name=f"{prefix}input"))
        nodes.extend(graph.node)
        initializers.extend(graph.initializer)
        sparse.extend(graph.sparse_initializer)
        value_infos.extend(graph.value_info)
    for name in outputs:
        _log_mean_softmax(nodes, initializers, [f"net{i}__{name}" for i in range(len(models))], name)

    # The input and outputs as the first member declares them, with their free "batch" dimension
    graph = helper.make_graph(nodes, "value_net_ensemble", [_graph_inputs(first)[0]], list(first.graph.output),
                              initializer=initializers, value_info=value_infos, sparse_initializer=sparse)
    model = helper.make_model(graph, opset_imports=list(first.opset_import), producer_name="ensemble_onnx.py")
    model.ir_version = max(m.ir_version for m in models)
    # The members in the file itself, so a duel log's net can be traced back to them
    helper.set_model_props(model, {"ensemble_members": ";".join(f"{os.path.basename(p)}={sha256(p)}" for p in paths)})
    onnx.checker.check_model(model)
    onnx.save(model, out_path)
    return model


def max_difference(out_path, paths, batch=16, seed=0):
    """Largest difference between the ensemble's probabilities and the mean of the members' on random rows (each output,
    softmax along its last axis), run on the CPU"""
    def session(path):
        return ort.InferenceSession(path, providers=["CPUExecutionProvider"])

    ensemble = session(out_path)
    names = [o.name for o in ensemble.get_outputs()]
    dim = ensemble.get_inputs()[0].shape[1]
    states = np.random.default_rng(seed).standard_normal((batch, dim)).astype(np.float32)

    def probabilities(values):
        values = values.astype(np.float64)
        e = np.exp(values - values.max(axis=-1, keepdims=True))
        return e / e.sum(axis=-1, keepdims=True)

    members = [dict(zip(names, session(path).run(names, {"state": states}))) for path in paths]
    result = dict(zip(names, ensemble.run(names, {"state": states})))
    return max(float(np.abs(probabilities(result[name]) - sum(probabilities(m[name]) for m in members) / len(members)).max())
               for name in names)


def main():
    parser = argparse.ArgumentParser(description="Average the win chances of several value nets in one ONNX file")
    parser.add_argument("--out", required=True, help="the ensemble's ONNX file")
    parser.add_argument("nets", nargs="+", help="the members' ONNX files (value nets with the same input)")
    args = parser.parse_args()
    # Entry in the run registry (the registry has no kind of its own for this): the members, the file and its parity
    with runlog.begin("other", name=os.path.splitext(os.path.basename(args.out))[0],
                      inputs={"nets": args.nets}, outputs={"net": args.out}) as run:
        ensemble_models(args.nets, args.out)
        diff = max(max_difference(args.out, args.nets, batch=16), max_difference(args.out, args.nets, batch=1, seed=1))
        print(f"Max diff of the probabilities, ensemble vs mean of the members (batch 16 and 1): {diff:.2e}")
        if diff > 1e-5:
            os.replace(args.out, args.out + ".failed")
            raise SystemExit(f"The ensemble does not match its members, kept as {args.out}.failed")
        run.result(members=len(args.nets), max_diff=diff, sha256=sha256(args.out))
        print(f"Wrote the ensemble of {len(args.nets)} nets to {args.out}")


if __name__ == "__main__":
    main()
