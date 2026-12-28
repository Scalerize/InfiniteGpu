using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Find one exact token without constructing a vocabulary dictionary or a tokenizer runtime.</summary>
internal sealed class MaskVocabulary(string maskText, int? maskId, int rows, CancellationToken ct)
{
    private int? _id;
    private bool _conflict;

    internal bool Contains(string name, byte[] data)
    {
        if (name == "vocab.txt")
        {
            using var lines = new StreamReader(new MemoryStream(data, writable: false));
            for (int id = 0; lines.ReadLine() is { } word; id++)
            {
                if ((id & 4095) == 0) ct.ThrowIfCancellationRequested();
                if (word == maskText) Record(id);
            }
        }
        else
        {
            var json = new Utf8JsonReader(data);
            if (!json.Read() || json.TokenType != JsonTokenType.StartObject) return false;
            if (name == "vocab.json") Vocabulary(ref json);
            else Tokenizer(ref json);
        }
        return !_conflict && _id.HasValue && (!maskId.HasValue || _id == maskId);
    }

    private void Record(int index)
    {
        if (index < 0 || index >= rows || _id.HasValue && _id != index) _conflict = true;
        _id = index;
    }

    private void Tokenizer(ref Utf8JsonReader json)
    {
        while (json.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (json.TokenType != JsonTokenType.PropertyName) continue;
            if (json.CurrentDepth == 1 && json.ValueTextEquals("added_tokens"))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.StartArray) throw new JsonException();
                while (json.Read() && json.TokenType != JsonTokenType.EndArray)
                {
                    ct.ThrowIfCancellationRequested();
                    if (json.TokenType != JsonTokenType.StartObject) throw new JsonException();
                    int id = -1;
                    bool match = false;
                    while (json.Read() && json.TokenType != JsonTokenType.EndObject)
                    {
                        if (json.TokenType != JsonTokenType.PropertyName) throw new JsonException();
                        bool content = json.ValueTextEquals("content"), number = json.ValueTextEquals("id");
                        if (!json.Read()) throw new JsonException();
                        if (content && json.TokenType == JsonTokenType.String) match = json.ValueTextEquals(maskText);
                        if (number && json.TokenType == JsonTokenType.Number && json.TryGetInt32(out int n)) id = n;
                        json.Skip();
                    }
                    if (match) Record(id);
                }
            }
            else if (json.CurrentDepth == 1 && json.ValueTextEquals("model"))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.StartObject) throw new JsonException();
            }
            else if (json.CurrentDepth == 2 && json.ValueTextEquals("vocab"))
            {
                if (!json.Read()) throw new JsonException();
                Vocabulary(ref json);
            }
            else json.Skip();
        }
    }

    private void Vocabulary(ref Utf8JsonReader json)
    {
        if (json.TokenType == JsonTokenType.StartArray)
        {
            // Unigram stores (word, score) pairs in token ID order.
            for (int id = 0; json.Read() && json.TokenType != JsonTokenType.EndArray; id++)
            {
                if ((id & 4095) == 0) ct.ThrowIfCancellationRequested();
                if (json.TokenType != JsonTokenType.StartArray || !json.Read() ||
                    json.TokenType != JsonTokenType.String) throw new JsonException();
                if (json.ValueTextEquals(maskText)) Record(id);
                while (json.Read() && json.TokenType != JsonTokenType.EndArray) json.Skip();
            }
            return;
        }
        if (json.TokenType != JsonTokenType.StartObject) throw new JsonException();
        while (json.Read() && json.TokenType != JsonTokenType.EndObject)
        {
            ct.ThrowIfCancellationRequested();
            if (json.TokenType != JsonTokenType.PropertyName) throw new JsonException();
            bool match = json.ValueTextEquals(maskText);
            if (!json.Read()) throw new JsonException();
            if (match) Record(json.TokenType == JsonTokenType.Number && json.TryGetInt32(out int id) ? id : -1);
            json.Skip();
        }
    }
}
