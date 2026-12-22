using InfiniteGPU.Compute.Hub;

internal static class CatalogTests
{
    public static void Run()
    {
        (string Task, string Model, bool Supported)[] cases =
        [
            ("visual-question-answering", "blip", true),
            ("visual-question-answering", "blip-2", true),
            ("visual-question-answering", "vilt", true),
            ("document-question-answering", "layoutlm", true),
            ("document-question-answering", "layoutlmv3", true),
            ("document-question-answering", "layoutlmv2", false),
            ("question-answering", "layoutlmv3", false),
            ("question-answering", "bert", true),
            ("text2text-generation", "t5", true),
            ("automatic-speech-recognition", "parakeet_tdt", true),
            ("automatic-speech-recognition", "whisper", true),
            ("zero-shot-audio-classification", "clap", true),
            ("zero-shot-audio-classification", "bert", false),
            ("text-to-audio", "vits", true),
            ("text-to-audio", "qwen3_omni_moe", false),
            ("image-text-to-text", "qwen4", true),
            ("image-text-to-text", "idefics3", true),
            ("image-text-to-text", "qwen2_audio", false),
            ("image-text-to-text", "qwen3_asr", false),
            ("image-text-to-text", "voxtral", false),
            ("image-text-to-text", "qwen2_5_omni", false),
            ("image-text-to-text", "qwen3_omni_moe", true)
        ];
        foreach (var (task, model, expected) in cases)
            if (PipelineCatalog.Supports(task, model) != expected)
                throw new InvalidOperationException($"Unexpected adapter for {task} and {model}.");
        Console.WriteLine($"PASS {cases.Length} offline pipeline catalog checks.");
    }
}
