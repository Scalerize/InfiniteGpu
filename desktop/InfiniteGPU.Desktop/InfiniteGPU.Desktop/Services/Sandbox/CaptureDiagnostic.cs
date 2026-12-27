using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Translate a bounded library report without exposing paths, exception text or user code.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CaptureDiagnostic(int Version, string Stage,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Required = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Optional = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? InvalidParameters = null)
{
    internal static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, MaxDepth = 16,
        PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict
    };

    internal static CaptureDiagnostic Read(JsonElement data, string? code)
    {
        var report = data.Deserialize<CaptureDiagnostic>(Protocol);
        if (report is not { Version: 1, Stage: "signature" or "binding" or "processor" or "capture"
                or "translation" or "objective" } || code == null) throw Invalid();
        if (report.Required != null || report.Optional != null)
        {
            if (report.Stage != "signature" || report.Required == null || report.Optional == null ||
                report.Required.Length + report.Optional.Length is < 1 or > 32) throw Invalid();
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (var names in new[] { report.Required, report.Optional })
            foreach (string name in names)
                if (name is not { Length: > 0 and <= 96 } || !unique.Add(name) ||
                    !Regex.IsMatch(name, @"\A[A-Za-z][A-Za-z0-9_]*\z", RegexOptions.NonBacktracking))
                    throw Invalid();
        }
        if (report.InvalidParameters is { } indices)
        {
            if (report.Stage != "objective" || code != "invalid_training" ||
                indices.Length is < 1 or > 32) throw Invalid();
            int previous = -1;
            foreach (int i in indices)
            {
                if (i <= previous || i >= 1023) throw Invalid();
                previous = i;
            }
        }
        return report;

        static InvalidDataException Invalid() => new("Invalid model diagnostics.");
    }

    internal const string ForecastMessage =
        "Use automatic forecasting, or provide one past_values series with a matching context and step range.";

    internal const string GuardMessage =
        "This model takes a different path for some sizes. Fix the affected dimensions or export the branches with torch.cond.";

    internal string Describe(string? code) => code switch
    {
        "context_exceeded" => "Shorten the text to fit this model’s context and your token limit.",
        "invalid_adapter" or "unsupported_adapter" =>
            "Check the adapter layout and make sure its projections match the selected base.",
        "missing_base" => "Choose the base model for this adapter.",
        "shape_mismatch" => "Check the input types, shapes and shared dimensions in the model signature.",
        "invalid_forecast" => ForecastMessage,
        "unsupported_guard" => GuardMessage,
        "head_selection_required" => "Choose named parameters and list the weights to train.",
        "invalid_generation" or "unsupported_generation" =>
            "Check the token limit and whether this model can generate text.",
        "limit_exceeded" => "Preparing this model exceeded the resource limit on this PC.",
        "unsupported_model" => "The installed library has no matching model class. Use an ONNX export or your own architecture.",
        _ => Stage switch
        {
            "signature" => "Check the model’s inputs and outputs. You can define a model signature in the advanced options.",
            "processor" => "Check the model’s processor and input format or supply tensors directly.",
            "binding" => "Check that the checkpoint, architecture and selected revision belong together.",
            "translation" => "The model uses operations the converter cannot export. Choose a compatible ONNX graph.",
            "objective" when InvalidParameters != null => "Some parameter names did not match trainable weights.",
            "objective" => "Check the loss, prediction output, label tensor and parameters to train.",
            _ => "The library could not capture this model with these inputs. Check the signature or choose a compatible ONNX graph."
        }
    };
}

internal sealed class CaptureIssue(CaptureDiagnostic diagnostic, string? code) : NotSupportedException(diagnostic.Describe(code))
{
    internal CaptureDiagnostic ForParameterCount(int parameters)
    {
        if (diagnostic.InvalidParameters is { Length: > 0 } indices && indices[^1] >= parameters)
            return diagnostic with { InvalidParameters = null };
        return diagnostic;
    }
}
