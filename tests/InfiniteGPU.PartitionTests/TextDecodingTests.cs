using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class TextDecodingTests
{
    [Theory]
    [InlineData("snapshot/config.json")]
    [InlineData("snapshot/unlisted.data")]
    [InlineData("processor/vocab.txt")]
    [InlineData("processor/tokenizer_config.json")]
    [InlineData("processor/other.bin")]
    [InlineData("processor/added_tokens.json")]
    public void StagedFilesAreRecheckedWhenTheWorkerOpensThem(string relative)
    {
        WithStaging(path =>
        {
            var (directory, ids) = TextDecoding.ReadVerified(path);
            Assert.Equal(Path.Combine(path, "processor"), directory);
            Assert.Equal(new[] { 1, 0 }, ids);
            File.AppendAllText(Path.Combine(path, relative), " ");
            Assert.Throws<InvalidDataException>(() => TextDecoding.ReadVerified(path));
        });
    }

    [Theory]
    [InlineData("version")]
    [InlineData("token")]
    [InlineData("count")]
    [InlineData("class")]
    [InlineData("nested")]
    public void ForgedControlCannotBindToTheStagedVocabulary(string mutation)
    {
        WithStaging(path =>
        {
            string file = Path.Combine(path, "request.json");
            var document = JsonNode.Parse(File.ReadAllBytes(file))!;
            var decode = document["decode"]!;
            if (mutation == "version") document["version"] = 2;
            if (mutation == "token") decode["tokenIds"] = new JsonArray(4);
            if (mutation == "count") decode["tokenIds"] = new JsonArray(0, 0, 0);
            if (mutation == "class") decode["className"] = "UnrelatedTokenizer";
            if (mutation == "nested")
            {
                decode["vocabSize"] = 5;
                decode["tokenIds"] = new JsonArray(4);
            }
            File.WriteAllText(file, document.ToJsonString());
            Assert.Throws<InvalidDataException>(() => TextDecoding.ReadVerified(path));
        });
    }

    [Theory]
    [InlineData("trust_remote_code")]
    [InlineData("custom_generate")]
    [InlineData("custom_pipeline")]
    [InlineData("custom_pipelines")]
    [InlineData("auto_map")]
    public void MatchingHashesNeverAuthorizeCustomHandlers(string option)
    {
        WithStaging(path => Assert.Throws<InvalidDataException>(() => TextDecoding.ReadVerified(path)), option);
    }

    [Fact]
    public void OnlyTheCurrentClosedControlSchemaIsAccepted()
    {
        WithStaging(path =>
        {
            string file = Path.Combine(path, "request.json");
            string control = File.ReadAllText(file);
            foreach (string prefix in new[] { "\"version\":1,", "\"other\":1,", "\"Version\":1," })
            {
                File.WriteAllText(file, "{" + prefix + control[1..]);
                Assert.Throws<JsonException>(() => TextDecoding.ReadVerified(path));
            }
        });
    }

    private static void WithStaging(Action<string> verify, string? customOption = null)
    {
        var config = new JsonObject
        {
            ["model_type"] = "encoder-decoder",
            ["decoder"] = new JsonObject { ["vocab_size"] = 4 }
        };
        if (customOption != null) config[customOption] = true;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(config);
        var vocabulary = new ProcessorSnapshot(new Dictionary<string, byte[]>
        {
            ["vocab.txt"] = Encoding.UTF8.GetBytes("a\nb\nc\nd\n"),
            ["tokenizer_config.json"] = "{\"tokenizer_class\":\"BertTokenizer\"}"u8.ToArray()
        }, InputProcessor.Text);
        var decoder = new TokenDecoder("BertTokenizerFast", vocabulary.Sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)), 4, 2);
        var descriptor = new TextDecoding(decoder, vocabulary, bytes);
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            descriptor.Write(temp.FullName, [1, 0], default);
            verify(temp.FullName);
        }
        finally { temp.Delete(true); }
    }
}
