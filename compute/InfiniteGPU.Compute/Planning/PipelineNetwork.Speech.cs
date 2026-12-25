namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public WaveformGeometry? Waveform { get; init; }
    public SpectrogramGeometry? Spectrogram { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string[]? SpeechLanguages => Zipformer?.Languages ?? SpeechEncoder?.Languages;
    internal bool HasSpeechOutputs => SpeechEncoder != null || Waveform != null || Zipformer != null ||
        Acoustic != null || Spectrogram != null || Windows is { Acoustic: true };
    internal string? SpeechTask { get; init; }

    internal PipelineNetwork ForSpeechTask(string task)
    {
        if (Windows is { Acoustic: true } windows) return windows.Select(this, task);
        return this with
        {
            SpeechTask = task,
            SpeechEncoder = SpeechEncoder == null ? null : SpeechEncoder with { Task = task },
            Waveform = Waveform == null ? null : Waveform with { Task = task },
            Zipformer = Zipformer == null ? null : Zipformer with { ExtractFeatures = task == "audio-feature-extraction" },
            Acoustic = Acoustic == null ? null : Acoustic with { Decoder = task == "automatic-speech-recognition" }
        };
    }

    // Audio tasks reuse exactly the same front end unless the classifier carries learned
    // per-layer coefficients. A final range also owns output-specific weights and metadata.
    internal string? SpeechCacheKey(LayerRange range)
    {
        if (SpeechTask == null || range.End == Blocks) return SpeechTask;
        if (Windows is { Acoustic: true } grid)
            return grid.TextOnly || range.End > grid.Depth + 1 ? SpeechTask : "encoder";
        bool weighted = SpeechTask == "audio-classification" &&
            (SpeechEncoder?.Weighted == true || Waveform?.Weighted == true);
        return weighted ? SpeechTask : "encoder";
    }
}
