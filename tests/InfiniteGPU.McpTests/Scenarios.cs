using System.Text.Json.Nodes;
using static InfiniteGPU.McpTests.Matrix;

namespace InfiniteGPU.McpTests;

// Independent protocol client, using only JSON-RPC over HTTPS.
internal static partial class Scenarios
{
    private static int _id;
    private static string Rpc(string method, JsonObject? parameters = null) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++_id, ["method"] = method, ["params"] = parameters ?? new() }.ToJsonString();

    private static string Call(string tool, JsonNode? args = null, bool nested = false)
    {
        JsonObject parameters = new() { ["name"] = "infinitegpu_" + tool, ["arguments"] = args?.DeepClone() ?? new JsonObject() };
        if (nested) parameters["_meta"] = new JsonObject { ["infinitegpu.app/parentExchange"] = "parent" };
        return Rpc("tools/call", parameters);
    }

    private static JsonObject Result(JsonObject response) => response["result"]?.AsObject() ??
        throw new InvalidOperationException("Unexpected RPC response");

    private static JsonObject Data(JsonObject response)
    {
        var result = Result(response);
        Require(result["isError"]?.GetValue<bool>() != true, "Unexpected tool error");
        return result["structuredContent"]!["data"]!.AsObject();
    }

    private static int Error(JsonObject response)
    {
        if (response["error"] is JsonObject error) return error["code"]!.GetValue<int>();
        var result = Result(response);
        Require(result["isError"]?.GetValue<bool>() == true, "Expected tool error");
        return JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!["status"]!.GetValue<int>();
    }

    private static JsonObject Parse(string raw)
    {
        Require(!raw.Contains(Fixture.Key) && !raw.Contains(Fixture.OtherKey) && !raw.Contains(Fixture.SigningMarker) &&
            !raw.Contains("x-ms-blob-type") && !raw.Contains("blob.core.windows.net"), "Secrets in MCP channel");
        return JsonNode.Parse(raw)!.AsObject();
    }

    private static string Initialize() => Rpc("initialize", new JsonObject
    {
        ["protocolVersion"] = "2025-11-25", ["capabilities"] = new JsonObject(),
        ["clientInfo"] = new JsonObject { ["name"] = "independent-test", ["version"] = "1" }
    });

    private static string Modern(string method)
    {
        JsonObject args = new()
        {
            ["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject()
            }
        };
        if (method == "tools/call") args["name"] = "infinitegpu_key";
        return Rpc(method, args);
    }

    private static async Task NewProtocolAsync(Func<string, Task<JsonObject>> send)
    {
        Require(Result(await send(Modern("server/discover")))["capabilities"]!["tools"] != null, "Tool capabilities");
        Require(Result(await send(Modern("tools/list")))["tools"]!.AsArray().Count > 0, "Modern list");
        Require(Data(await send(Modern("tools/call")))["synthetic"]!.GetValue<bool>(), "Modern call");
    }

    private static async Task<Dictionary<string, JsonObject>> DiscoverAsync(Func<string, Task<JsonObject>> send, int count)
    {
        var list = new Dictionary<string, JsonObject>();
        var page = Result(await send(Rpc("tools/list")));
        Require(page["nextCursor"] == null, "The hosted catalog should fit on a single page");
        foreach (var tool in page["tools"]!.AsArray())
        {
            string name = tool!["name"]!.GetValue<string>();
            Require(name.StartsWith("infinitegpu_") && tool["outputSchema"]!["type"]!.GetValue<string>() == "object", name);
            list.Add(name["infinitegpu_".Length..], tool["inputSchema"]!["examples"]![0]!.AsObject());
        }
        Require(list.Count == count, "Missing operations " + list.Count);
        return list;
    }

    private static string ResultHandle(JsonObject result) =>
        result["items"]![0]!["outputs"]!["file"]!["transferId"]!.GetValue<string>();
}
