using System.Text.Json;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    // This is a wire-format fixture, not a qualification of the model weights.
    private void ToolFormats()
    {
        const string model = "Qwen/Qwen3.5-0.8B";
        const string pin = "2fc06364715b967f1860aea9cf38778875588b17";
        const string image = "image-text-to-text", video = "video-text-to-text";
        const string imageSlot = "<|vision_start|><|image_pad|><|vision_end|>";
        const string videoSlot = "<|vision_start|><|video_pad|><|vision_end|>";
        const string assistant = "<|im_start|>assistant\n<think>\n\n</think>\n\n";
        Require(ToolProtocol.Supports(model, pin, image) && ToolProtocol.Supports(model, pin, video) &&
            ToolProtocol.Supports(model, pin, "text-generation") &&
            !ToolProtocol.Supports(model, pin, "audio-text-to-text") && !ToolProtocol.Supports(model, "main", image) &&
            !ToolProtocol.Supports("Qwen/Qwen3-VL-2B-Instruct", pin, image));
        int version = ToolProtocol.OutputVersion(model, pin, image);
        Require(version == 2 && ToolProtocol.CanRead(version) && !ToolProtocol.CanRead(3));
        var schema = JsonElement.Parse("""
            {"type":"object","properties":{"city":{"type":"string"},"days":{"type":"integer","minimum":1}},
             "required":["city","days"],"additionalProperties":false}
            """);
        ToolDefinition[] tools = [new("function", new ToolFunction("weather", schema))];
        var user = new ChatTurn("user", JsonSerializer.SerializeToElement("Paris?"));
        var prior = new ChatTurn("assistant", JsonSerializer.SerializeToElement("Prior reply"));
        const string call = "<tool_call>\n<function=weather>\n<parameter=city>\nParis\n</parameter>\n" +
            "<parameter=days>\n2\n</parameter>\n</function>\n</tool_call>";
        Guid id = Guid.NewGuid();
        var calls = ToolProtocol.Extract(id, call, "stop", tools, version: version) ??
            throw new InvalidOperationException("The simulated Qwen3.5 call was not parsed.");
        Require(calls is [{ Function.Name: "weather" }] &&
            calls[0].Function.Arguments == """{"city":"Paris","days":2}""");
        ChatTurn[] messages = [user, prior, user, new("assistant", default, calls),
            new("tool", JsonSerializer.SerializeToElement("23.58"), ToolCallId: calls[0].Id)];
        foreach (var (pipeline, slot) in new[] { (image, imageSlot), (video, videoSlot), ("text-generation", "") })
        {
            var prompt = ToolProtocol.Render(model, pin, messages, tools, pipeline: pipeline);
            var expected = "<|im_start|>user\nParis?<|im_end|>\n<|im_start|>assistant\nPrior reply<|im_end|>\n" +
                "<|im_start|>user\n" + slot + "Paris?<|im_end|>\n" + assistant + call + "<|im_end|>\n" +
                "<|im_start|>user\n<tool_response>\n23.58\n</tool_response><|im_end|>\n" + assistant;
            Require(prompt.StartsWith("<|im_start|>system\n# Tools\n\n", StringComparison.Ordinal) &&
                prompt.Contains("<tools>\n") && prompt.EndsWith(expected, StringComparison.Ordinal));
        }
        foreach (var (invalid, reason) in new[]
        {
            (call, "length"), (call[..^1], "stop"), (call.Replace("weather", "unknown"), "stop"),
            (call.Replace("days", "city"), "stop"), (call.Replace("2", "0"), "stop"),
            (call.Replace("2", "\"2\""), "stop"), (call.Replace("Paris", "<function=other>"), "stop"),
            (call + "suffix", "stop"), ("<tool_call>{\"name\":\"weather\",\"arguments\":{}}</tool_call>", "stop")
        })
        {
            try { ToolProtocol.Extract(id, invalid, reason, tools, version: version); }
            catch (CompletionError error) when (error.Status == 422) { continue; }
            throw new InvalidOperationException("An invalid XML tool result was accepted.");
        }
        Console.WriteLine("PASS Qwen3.5 pinned text/image/video markers and XML calls (format fixture only).");
    }
}
