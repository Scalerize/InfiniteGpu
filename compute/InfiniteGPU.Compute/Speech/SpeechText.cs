namespace InfiniteGPU.Compute.Speech;

/// <summary>Stable utterance boundaries shared by the dispatcher and a single offline worker.</summary>
public static class SpeechText
{
    public static IEnumerable<string> Split(string text, int window)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(window);
        int start = 0;
        while (start < text.Length)
        {
            while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
            if (start == text.Length) yield break;

            int end = start + Math.Min(window, text.Length - start);
            if (end < text.Length)
            {
                int word = -1;
                for (int i = end; i > start; i--)
                {
                    if (!char.IsWhiteSpace(text[i])) continue;
                    if (word < 0) word = i;
                    if (text[i - 1] is '.' or '!' or '?' or '。' or '！' or '？')
                    {
                        word = i;
                        break;
                    }
                }
                if (word > start) end = word;
                else if (char.IsSurrogatePair(text, end - 1)) end += end == start + 1 ? 1 : -1;
            }
            yield return text[start..end].TrimEnd();
            start = end;
        }
    }
}
