using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class OnnxSignatureReader
{
    private Dictionary<string, string?[]?>? _axes;

    private void DescribeTrainingInputs()
    {
        if (_axes == null) return;
        // The ONNX Runtime training exporter exposes the optimizer's state as
        // formal inputs. Only matched parameter, buffer and result triples are
        // internal. Ordinary inference and user-named inputs stay untouched.
        const string reset = "lazy_reset_grad";
        const string suffix = "_grad.accumulation.buffer";
        if (_axes.ContainsKey(reset))
        {
            var results = _outputs.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            var reserved = new HashSet<string>(StringComparer.Ordinal);
            foreach (var port in _inputs)
            {
                if (!port.Name.EndsWith(suffix, StringComparison.Ordinal)) continue;
                string parameter = port.Name[..^suffix.Length];
                if (parameter.Length == 0 || !_axes.ContainsKey(parameter) ||
                    !results.Contains(parameter + "_grad.accumulation.out")) continue;
                reserved.Add(parameter);
                reserved.Add(port.Name);
            }
            if (reserved.Count != 0) _inputs.RemoveAll(p => p.Name == reset || reserved.Contains(p.Name));
        }

        if (_inputs.Any(p => _axes[p.Name] == null)) return;
        var shared = TrainingInputAxes.SharedNames(_inputs.Select(p => (p.Name, _axes[p.Name]!)));
        for (int i = 0; i < _inputs.Count; i++)
            if (shared.Contains(_inputs[i].Name)) _inputs[i] = _inputs[i] with { Shared = true };
    }
}
