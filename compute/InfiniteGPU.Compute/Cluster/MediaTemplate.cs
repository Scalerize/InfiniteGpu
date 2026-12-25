namespace InfiniteGPU.Compute.Cluster;

/// <summary>Recognize a literal assistant suffix without interpreting a template or storing its contents.</summary>
internal static class MediaTemplate
{
    private const string Default = "{%- set enable_thinking = enable_thinking | default(false) -%}";
    private static readonly string[] Footer =
    [
        "{%- if add_generation_prompt -%}", "{{- \"<|im_start|>assistant\\n\" -}}",
        "{%- if enable_thinking -%}", "{{- \"<think>\" -}}", "{%- else -%}",
        "{{- \"<think></think>\" -}}", "{%- endif -%}", "{%- endif -%}"
    ];

    internal static (bool EmptyThinking, bool MaskedThinking, bool MaxEffort) Read(TextReader template)
    {
        // Only exact, non-empty lines matter. An unrelated line can be arbitrarily long.
        Span<char> line = stackalloc char[256];
        int state = 0, used = 0;
        bool disabled = false, masked = false, maxDefault = false, maxEffort = false;
        int maskState = 0;
        while (true)
        {
            int value = template.Read();
            if (value is not (-1 or '\n' or '\r'))
            {
                if (used == 0 && char.IsWhiteSpace((char)value)) continue;
                if (used < line.Length) line[used++] = (char)value;
                else if (!char.IsWhiteSpace((char)value)) used = line.Length + 1;
                continue;
            }
            if (used > 0)
            {
                var current = line[..Math.Min(used, line.Length)].TrimEnd();
                if (current.SequenceEqual("[gMASK]<sop>")) masked = true;
                if (masked && used <= line.Length)
                {
                    if (current.StartsWith("{%- set effective_reasoning_effort =", StringComparison.Ordinal))
                        maxDefault = current.EndsWith("else 'max' -%}", StringComparison.Ordinal);
                    if (maxDefault && current.SequenceEqual("{%- if effective_reasoning_effort is not none -%}" +
                        "<|system|>Reasoning Effort: {{ effective_reasoning_effort | capitalize }}{%- endif -%}"))
                        maxEffort = true;
                }
                maskState = current.SequenceEqual(Footer[0]) ? 1 :
                    maskState == 1 && current.SequenceEqual("<|assistant|>{{- '<think>' -}}") ? 2 :
                    maskState == 2 && current.SequenceEqual("{%- endif -%}") ? 3 : 0;
                if (current.StartsWith("{%- set enable_thinking ", StringComparison.Ordinal))
                    disabled = used <= line.Length && current.SequenceEqual(Default);
                state = used <= line.Length && current.SequenceEqual(Footer[0]) ? 1 :
                    state is > 0 && state < Footer.Length && used <= line.Length &&
                    current.SequenceEqual(Footer[state]) ? state + 1 : 0;
                used = 0;
            }
            if (value == -1) return (disabled && state == Footer.Length, masked && maskState == 3,
                masked && maskState == 3 && maxEffort);
        }
    }
}
