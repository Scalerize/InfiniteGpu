"""Expand ORT's private gradient operators into validated standard ONNX.

The source model is restricted to standard operators before differentiation.
Extra domains are accepted only from the pinned builder and expansions below.
"""

from __future__ import annotations

from itertools import chain

from onnx import TensorProto as T, helper

from .contract import BridgeError, require
from .onnx_graph import shape


def values(graph) -> set[str]:
    return {t.name for t in chain(graph.input, graph.output, graph.initializer, graph.value_info)} | {
        name for node in graph.node for name in node.output if name
    }


def _attributes(node, allowed: str) -> dict:
    attributes = {a.name: helper.get_attribute_value(a) for a in node.attribute}
    require(attributes.keys() <= set(allowed.split()), "unsupported_graph")
    return attributes


class StandardOps:
    def __init__(self, graph, reserved=(), *, forward=None):
        self.names = values(graph).union(reserved)
        self.serial = 0
        self.nodes = []
        # ORT may strip intermediate value_info when serializing the joint
        # graph. Keep shapes from the checked, inferred forward graph as well.
        self.shapes = {}
        for g in ((graph,) if forward is None else (graph, forward)):
            self.shapes.update({v.name: shape(v) for v in chain(g.input, g.output, g.value_info)
                                if v.type.tensor_type.HasField("shape")})
            self.shapes.update({t.name: list(t.dims) for t in g.initializer})
        # A builder may omit value_info for the Shape node it inserted
        # immediately before GatherGrad. Its source still proves the rank.
        for node in graph.node:
            if not node.domain and node.op_type == "Shape" and node.input[0] in self.shapes:
                options = _attributes(node, "start end")
                axes = self.shapes[node.input[0]][options.get("start"):options.get("end")]
                self.shapes[node.output[0]] = [len(axes)]

    def fresh(self) -> str:
        while True:
            self.serial += 1
            name = f"ig_train_{self.serial}"
            if name not in self.names:
                return name

    def emit(self, op: str, *inputs: str, out: str | None = None, **attributes) -> str:
        name = out or self.fresh()
        self.nodes.append(helper.make_node(op, list(inputs), [name], **attributes))
        return name

    def ints(self, *values: int) -> str:
        return self.emit("Constant", value_ints=list(values))

    def scalar(self, value: float, like: str) -> str:
        return self.emit("CastLike", self.emit("Constant", value_float=float(value)), like)

    def lower(self, graph):
        for node in graph.node:
            if node.domain == "":
                self.nodes.append(node)
                continue
            require(node.domain == "com.microsoft", "unsupported_graph")
            operator = node.op_type
            if operator in ("ReluGrad", "TanhGrad", "SigmoidGrad", "LeakyReluGrad"):
                self._activation(node)
            elif operator in ("SoftmaxGrad_13", "LogSoftmaxGrad_13"):
                self._softmax(node)
            elif operator == "Scale":
                scale = _attributes(node, "scale_down").get("scale_down", 0)
                require(scale in (0, 1), "unsupported_graph")
                (out,) = node.output
                x, factor = node.input
                self.emit("Div" if scale else "Mul", x, self.emit("CastLike", factor, x), out=out)
            elif operator == "SoftmaxCrossEntropyLossGrad":
                self._entropy(node)
            elif operator == "FusedMatMul":
                self._matmul(node)
            elif operator == "GatherGrad":
                self._gather(node)
            elif operator == "LayerNormalizationGrad":
                self._layer_norm(node)
            elif operator == "ConvGrad":
                self._convolution(node)
            else:
                raise BridgeError("unsupported_graph")
        del graph.node[:]
        graph.node.extend(self.nodes)

    def _activation(self, node):
        op = node.op_type
        attrs = _attributes(node, "alpha" if op == "LeakyReluGrad" else "")
        dy, y = node.input
        (out,) = node.output
        if op in ("ReluGrad", "LeakyReluGrad"):
            zero = self.scalar(0, y)
            alpha = attrs.get("alpha", 0.01 if op == "LeakyReluGrad" else 0)
            require(alpha >= 0, "unsupported_graph")
            negative = self.emit("Mul", dy, self.scalar(alpha, dy)) if alpha else zero
            self.emit("Where", self.emit("Greater", y, zero), dy, negative, out=out)
        else:
            term = self.emit("Mul", y, y) if op == "TanhGrad" else y
            derivative = self.emit("Sub", self.scalar(1, y), term)
            if op == "SigmoidGrad":
                derivative = self.emit("Mul", y, derivative)
            self.emit("Mul", dy, derivative, out=out)

    def _softmax(self, node):
        axes = self.ints(_attributes(node, "axis").get("axis", -1))
        dy, y = node.input
        (out,) = node.output
        if node.op_type == "SoftmaxGrad_13":
            dot = self.emit("ReduceSum", self.emit("Mul", y, dy), axes, keepdims=1)
            self.emit("Mul", y, self.emit("Sub", dy, dot), out=out)
        else:
            total = self.emit("ReduceSum", dy, axes, keepdims=1)
            self.emit("Sub", dy, self.emit("Mul", self.emit("Exp", y), total), out=out)

    def _entropy(self, node):
        dy, log_prob, target = node.input
        (out,) = node.output
        reduction = _attributes(node, "reduction").get("reduction", b"mean")
        require(reduction in (b"sum", b"mean") and len(self.shapes[log_prob]) == 2
                and len(self.shapes[target]) == 1, "unsupported_graph")
        depth = self.emit("Gather", self.emit("Shape", log_prob), self.emit("Constant", value_int=1))
        # OneHot has limited CPU kernel support for 16-bit types. Construct a
        # floating mask, then match the original prediction precision.
        mask = self.emit("OneHot", self.emit("Cast", target, to=T.INT64), depth,
                         self.emit("Constant", value_floats=[0.0, 1.0]))
        delta = self.emit("Sub", self.emit("Exp", log_prob), self.emit("CastLike", mask, log_prob))
        if reduction == b"mean":
            dy = self.emit("Div", dy, self.emit("CastLike", self.emit("Size", target), dy))
        self.emit("Mul", dy, delta, out=out)

    def _matmul(self, node):
        attributes = _attributes(node, "transA transB transBatchA transBatchB alpha")
        require(not attributes.get("transBatchA") and not attributes.get("transBatchB"), "unsupported_graph")
        (out,) = node.output
        operands = []
        for x, flag in zip(node.input, ("transA", "transB"), strict=True):
            if attributes.get(flag):
                rank = len(self.shapes[x])
                require(rank >= 2, "unsupported_graph")
                x = self.emit("Transpose", x, perm=[*range(rank - 2), rank - 1, rank - 2])
            operands.append(x)
        alpha = attributes.get("alpha", 1.0)
        if alpha == 1.0:
            self.emit("MatMul", *operands, out=out)
        else:
            self.emit("Mul", self.emit("MatMul", *operands), self.scalar(alpha, operands[0]), out=out)

    def _gather(self, node):
        # Move the selected axis to the front for ScatterND. A selection of
        # a single token in [batch, sequence, hidden] has a scalar index.
        # A tensor of indices introduces its own dimensions at the axis.
        # Its contributions must add up when several indices coincide.
        data_shape, indices, updates = node.input
        (out,) = node.output
        axis = _attributes(node, "axis").get("axis", 0)
        zero = self.emit("Expand", self.scalar(0, updates), data_shape)
        coords = self.emit("Unsqueeze", self.emit("Cast", indices, to=T.INT64), self.ints(-1))
        if axis == 0:
            self.emit("ScatterND", zero, coords, updates, out=out, reduction="add")
            return
        dimensions = self.shapes.get(data_shape)
        require(dimensions and len(dimensions) == 1 and type(dimensions[0]) is int, "unsupported_graph")
        rank = dimensions[0]
        require(-rank <= axis < rank, "unsupported_graph")
        axis %= rank
        if indices in self.shapes:
            index_rank = len(self.shapes[indices])
        else:
            require(updates in self.shapes, "unsupported_graph")
            index_rank = len(self.shapes[updates]) - rank + 1
            require(index_rank >= 0, "unsupported_graph")
        zero = self.emit("Transpose", zero, perm=[axis, *range(axis), *range(axis + 1, rank)])
        if index_rank:
            end = axis + index_rank
            updates = self.emit("Transpose", updates, perm=[
                *range(axis, end), *range(axis), *range(end, rank - 1 + index_rank),
            ])
        result = self.emit("ScatterND", zero, coords, updates, reduction="add")
        self.emit("Transpose", result, out=out, perm=[*range(1, axis + 1), 0, *range(axis + 1, rank)])

    def _layer_norm(self, node):
        attrs = _attributes(node, "axis epsilon stash_type")
        dy, x, weight, mean, invstd = node.input
        dx, dw, db = node.output
        dims = self.shapes[x]
        start = attrs.get("axis", -1)
        start = start + len(dims) if start < 0 else start
        require(0 <= start < len(dims) and self.shapes[weight] == dims[start:], "unsupported_graph")
        normalized = self.emit("Mul", self.emit("Sub", self.emit("CastLike", x, mean), mean), invstd)
        upstream = self.emit("CastLike", dy, mean)
        if dx:
            axes = self.ints(*range(start, len(dims)))
            weighted = self.emit("Mul", upstream, self.emit("CastLike", weight, mean))
            centered = self.emit("Sub", weighted, self.emit("ReduceMean", weighted, axes, keepdims=1))
            projection = self.emit("ReduceMean", self.emit("Mul", weighted, normalized), axes, keepdims=1)
            tangent = self.emit("Sub", centered, self.emit("Mul", normalized, projection))
            self.emit("CastLike", self.emit("Mul", tangent, invstd), x, out=dx)
        for result in (dw, db):
            if result:
                value = self.emit("Mul", upstream, normalized) if result == dw else upstream
                if start:
                    value = self.emit("ReduceSum", value, self.ints(*range(start)), keepdims=0)
                self.emit("CastLike", value, weight, out=result)

    def _convolution(self, node):
        attrs = _attributes(node, "group auto_pad kernel_shape strides pads dilations")
        dy, x, weight = node.input
        dx, dw, db = [*node.output, *([""] * (3 - len(node.output)))]
        kernel = self.shapes[weight][2:]
        rank = len(kernel)
        require(1 <= rank <= 3 and all(type(k) is int and k > 0 for k in kernel), "unsupported_graph")
        require(attrs.get("group", 1) == 1 and attrs.get("auto_pad", b"NOTSET") in (b"NOTSET", b"VALID"),
                "unsupported_graph")
        strides, dilation = (attrs.get(key, [1] * rank) for key in ("strides", "dilations"))
        pads = attrs.get("pads", [0] * (2 * rank))
        require(len(pads) == 2 * rank and len(strides) == len(dilation) == rank, "unsupported_graph")
        if dx:
            extra = []
            for axis, step in enumerate(strides):
                if step == 1:
                    extra.append(0)
                    continue
                size = self.shapes[x][axis + 2]
                require(type(size) is int, "unsupported_graph")
                width = dilation[axis] * (kernel[axis] - 1) + 1
                extra.append((size + pads[axis] + pads[axis + rank] - width) % step)
            self.emit("ConvTranspose", dy, weight, out=dx, strides=strides, dilations=dilation,
                      pads=pads, kernel_shape=kernel, output_padding=extra)
        spatial = list(range(2, 2 + rank))
        if dw:
            # Cross-correlate the minibatch as the channel axis. Exchanging
            # dilation and stride gives one sample per original kernel tap.
            order = [1, 0, *spatial]
            samples = self.emit("Transpose", x, perm=order)
            updates = self.emit("Transpose", dy, perm=order)
            correlation = self.emit("Conv", samples, updates, pads=pads, strides=dilation, dilations=strides)
            cropped = self.emit("Slice", correlation, self.ints(*([0] * rank)), self.ints(*kernel), self.ints(*spatial))
            self.emit("Transpose", cropped, out=dw, perm=order)
        if db:
            self.emit("ReduceSum", dy, self.ints(0, *spatial), out=db, keepdims=0)
