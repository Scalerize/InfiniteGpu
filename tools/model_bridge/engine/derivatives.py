"""Bind a scalar objective and its independently verifiable gradient ports."""

from __future__ import annotations

from dataclasses import dataclass

import torch

from .contract import BridgeError, MAX_TENSORS, require
from .ports import check_ports, gradient_outputs, parameter_inputs
from .sources import Program
from .tensors import metadata


@dataclass(frozen=True)
class Differentiation:
    loss_index: int
    parameters: tuple[tuple[str, torch.Tensor], ...]
    inputs: tuple[tuple[int, str], ...]

    @classmethod
    def select(cls, program: Program) -> Differentiation | None:
        specification = program.request.training
        if specification is None:
            return None
        params = tuple((name, tensor) for name, tensor in program.module.inner.named_parameters()
                       if tensor.requires_grad)
        inputs = tuple((i, spec.name) for i, spec in enumerate(program.request.inputs)
                       if spec.name in specification.inputs)
        require(0 < len(params) + len(inputs) <= MAX_TENSORS, "invalid_training")
        return cls(program.request.outputs.index(specification.loss), params, inputs)

    def parameter_inputs(self) -> list[dict]:
        return parameter_inputs((key, metadata(param)) for key, param in self.parameters)

    def gradient_outputs(self) -> list[dict]:
        return gradient_outputs((key for key, _ in self.parameters), (key for _, key in self.inputs))

    def evaluate(self, args: tuple, outputs: tuple) -> tuple:
        loss = outputs[self.loss_index]
        require(loss.ndim == 0 and loss.is_floating_point() and loss.requires_grad, "invalid_training")
        targets = tuple(p for _, p in self.parameters) + tuple(args[i] for i, _ in self.inputs)
        return torch.autograd.grad(loss, targets, allow_unused=True, materialize_grads=True)

    def joint(self, module: torch.nn.Module, args: tuple, dynamic: bool):
        """Trace a functional backward against the already validated forward.

        Joint capture has no optimizer side effects. Changes to optimizer state,
        checkpoint commits and gradient reductions belong to the orchestrator.
        """
        from torch.fx.experimental import _config
        from torch.fx.experimental.proxy_tensor import make_fx

        params = {"inner." + key: tensor for key, tensor in self.parameters}
        require(params.keys() <= dict(module.named_parameters()).keys(), "invalid_training")
        count = len(params)
        differentiated = tuple(range(count)) + tuple(count + i for i, _ in self.inputs)

        def objective(*values):
            weights = dict(zip(params, values[:count], strict=True))
            result = torch.func.functional_call(module, weights, values[count:], tie_weights=True)
            return result[self.loss_index], result

        derive = torch.func.grad_and_value(objective, argnums=differentiated, has_aux=True)

        def joint(*values):
            gradients, (_, result) = derive(*values)
            return (*result, *gradients)

        values = tuple(params.values()) + args
        try:
            # Coincident example sizes (batch=frames, width=channels, etc.)
            # are not evidence of shared symbols. Preserve independence until
            # torch.export applies the explicitly declared dimension groups.
            with _config.patch(use_duck_shape=False):
                graph = make_fx(joint, tracing_mode="symbolic" if dynamic else "real",
                                _allow_non_fake_inputs=True)(*values)
        except (ValueError, RuntimeError) as error:
            raise BridgeError("invalid_training") from error
        return graph, values


class LiftedGradients(torch.nn.Module):
    """Expose selected AOT weights and data while keeping frozen state local.

    The PyTorch 2.10 experimental API retains the original symbolic context.
    Explicitly check both gradient names and order before lowering to ONNX.
    """

    def __init__(self, exported, training: Differentiation):
        super().__init__()
        from torch.export.experimental import _export_forward_backward
        from torch.export.graph_signature import InputKind, OutputKind

        joint = _export_forward_backward(exported, training.loss_index)
        self.program = joint.graph_module
        params = {"inner." + key: i for i, (key, _) in enumerate(training.parameters)}
        symbols = []
        placements = []
        for index, port in enumerate(joint.graph_signature.input_specs):
            if port.kind == InputKind.USER_INPUT:
                placements.append(len(params) + len(symbols))
                symbols.append((port.arg.name, f"arg{index}_1"))
            elif port.kind == InputKind.PARAMETER and port.target in params:
                placements.append(params[port.target])
            else:
                require(port.kind in (InputKind.PARAMETER, InputKind.BUFFER, InputKind.CONSTANT_TENSOR),
                        "unsupported_state")
                state = joint.state_dict.get(port.target, joint.constants.get(port.target))
                require(isinstance(state, torch.Tensor), "unsupported_state")
                key = f"frozen_{index}"
                self.register_buffer(key, state.detach())
                placements.append(key)
        self.placements = tuple(placements)
        inputs = {identifier: len(params) + pos for pos, (index, _) in enumerate(training.inputs)
                  for identifier in symbols[index]}
        gradients = [None] * (len(params) + len(training.inputs))
        outputs = []
        for index, port in enumerate(joint.graph_signature.output_specs):
            if port.kind in (OutputKind.USER_OUTPUT, OutputKind.LOSS_OUTPUT):
                require((port.kind == OutputKind.LOSS_OUTPUT) == (len(outputs) == training.loss_index),
                        "invalid_training")
                outputs.append(index)
            elif port.kind == OutputKind.GRADIENT_TO_PARAMETER:
                gradients[params[port.target]] = index
            elif port.kind == OutputKind.GRADIENT_TO_USER_INPUT:
                gradients[inputs[port.target]] = index
            else:
                raise BridgeError("unsupported_state")
        require(None not in gradients, "invalid_training")
        self.projections = tuple(outputs + gradients)

    def forward(self, *values):
        lifted = tuple(values[item] if isinstance(item, int) else getattr(self, item) for item in self.placements)
        result = self.program(*lifted)
        return tuple(result[i] for i in self.projections)


def ports(program: Program, training: Differentiation | None, exporting: bool) -> tuple[list[dict], list[dict]]:
    inputs = [spec.value() for spec in program.request.inputs]
    outputs = [{"name": key, "role": "output"} for key in program.request.outputs]
    if training:
        if exporting:
            inputs = training.parameter_inputs() + inputs
        outputs[training.loss_index]["role"] = "loss"
        outputs.extend(training.gradient_outputs())
    check_ports(inputs, outputs)
    return inputs, outputs
