using AngleSharp.Html.Parser;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace InfiniteGPU.Tools;

internal sealed record SearchContents(bool Highlights = true);
internal sealed record SearchBody(string Query, SearchContents Contents, int NumResults = 5);
internal sealed record SearchHit(string Title, string Url, string Excerpt);
internal sealed record PageExcerpt(string Url, string Title, string Text, bool Truncated);

internal static class WebTools
{
    internal static async Task<string> SearchAsync(SearchCredential search, string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Any(char.IsControl)) throw new ToolException("Enter search terms.");
        bool exa = search.Provider == SearchProvider.Exa;
        using var request = exa ?
            new HttpRequestMessage(HttpMethod.Post, "https://api.exa.ai/search")
            {
                Content = JsonContent.Create(new SearchBody(query, new SearchContents()), ToolsJson.Default.SearchBody)
            } :
            new HttpRequestMessage(HttpMethod.Get, "https://api.search.brave.com/res/v1/web/search?count=5&text_decorations=false&q=" +
                Uri.EscapeDataString(query));
        request.Headers.Add(exa ? "x-api-key" : "X-Subscription-Token", search.Key);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await PublicHttp.Client.SendAsync(request, ct).ConfigureAwait(false);
        PublicHttp.RequireSuccess(response);
        if (response.Content.Headers.ContentType?.MediaType != "application/json") throw new ToolException("Expected search results.");
        var root = await response.Content.ReadFromJsonAsync(ToolsJsonElement.Default.JsonElement, ct).ConfigureAwait(false);
        return Results(root, exa);
    }

    internal static string Results(JsonElement root, bool exa)
    {
        if (!exa && !root.TryGetProperty("web", out root)) return "[]";
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new ToolException("The search response was incomplete.");
        var hits = new List<SearchHit>(5);
        foreach (var hit in results.EnumerateArray())
        {
            if (!hit.TryGetProperty("url", out var url) || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var link)) continue;
            try { PublicHttp.Validate(link); }
            catch (ToolException) { continue; }
            var title = hit.TryGetProperty("title", out var name) ? name.GetString() : null;
            var text = exa && hit.TryGetProperty("highlights", out var highlights) && highlights.ValueKind == JsonValueKind.Array ?
                string.Join(" ", highlights.EnumerateArray().Take(2).Select(v => v.GetString())) :
                hit.TryGetProperty("description", out var description) ? description.GetString() : null;
            hits.Add(new SearchHit(Clip(title ?? link.Host, 160), link.AbsoluteUri, Clip(text ?? "", 512)));
            if (hits.Count == 5) break;
        }
        return JsonSerializer.Serialize(hits.ToArray(), ToolsJson.Default.SearchHitArray);
    }

    internal static async Task<string> ReadAsync(Uri url, CancellationToken ct)
    {
        for (int hop = 0; hop <= 3; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, PublicHttp.Validate(url));
            request.Headers.Accept.ParseAdd("text/html, text/plain");
            using var response = await PublicHttp.Client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect &&
                response.Headers.Location is { } location)
            {
                url = new Uri(url, location);
                continue;
            }
            PublicHttp.RequireSuccess(response);
            var mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            if (mime is not ("text/html" or "text/plain")) throw new ToolException("Only plain text and HTML are supported.");
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return await ExtractAsync(url, body, mime == "text/html", ct).ConfigureAwait(false);
        }
        throw new ToolException("Too many redirects.");
    }

    internal static async Task<string> ExtractAsync(Uri url, string body, bool html, CancellationToken ct)
    {
        var title = "";
        var text = body;
        if (html)
        {
            // The standalone parser has no browsing context loader, script engine, CSS or external resources.
            using var document = await new HtmlParser().ParseDocumentAsync(body, ct).ConfigureAwait(false);
            title = document.Title ?? "";
            foreach (var node in document.QuerySelectorAll("script,style,noscript,svg,template,iframe,object,form,[hidden]"))
                node.Remove();
            var content = document.QuerySelector("main,article") ?? document.Body;
            var builder = new StringBuilder(2048);
            if (content != null)
            {
                var iterator = document.CreateNodeIterator(content, AngleSharp.Dom.FilterSettings.Text);
                while (iterator.Next() is { } node && builder.Length <= 8000)
                {
                    ct.ThrowIfCancellationRequested();
                    var fragment = node.TextContent.AsSpan().Trim();
                    if (!fragment.IsEmpty) builder.Append(fragment[..Math.Min(fragment.Length, 8001)]).Append(' ');
                }
            }
            text = builder.ToString();
        }
        // Keep the entire JSON result below the inference limit, even with escaping.
        var excerpt = new PageExcerpt(url.AbsoluteUri, Clip(title, 256), Clip(text, 8000), text.Length > 8000);
        var encoded = JsonSerializer.Serialize(excerpt, ToolsJson.Default.PageExcerpt);
        if (Encoding.UTF8.GetByteCount(encoded) > 32000)
            encoded = JsonSerializer.Serialize(excerpt with { Text = Clip(text, 3000), Truncated = true }, ToolsJson.Default.PageExcerpt);
        return encoded;
    }

    private static string Clip(string value, int max) =>
        value.Length <= max ? value : value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)];
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonElement))]
internal partial class ToolsJsonElement : System.Text.Json.Serialization.JsonSerializerContext;
