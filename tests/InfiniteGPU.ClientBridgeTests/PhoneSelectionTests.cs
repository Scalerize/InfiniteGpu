using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;

internal static partial class PhoneProviderTests
{
    private static async Task CheckVariableOutputsAsync(Uri api)
    {
        await using var channel = new TestKernelHost.TestChannel();
        foreach (var mask in new bool[][] { [false, false, false, false], [true, false, false, true], [true, true, true, true] })
        {
            var fixture = new PhoneTestState(mask: mask);
            using var http = new HttpClient(new TestStore(fixture)) { BaseAddress = api };
            var executor = new PortableExecution(new MobileArtifacts(http, "test-token", fixture.Storage), channel);
            var job = await executor.ExecuteAsync(Lease(fixture), "owner", Resources.Offer(Preferences), default);
            Check(fixture is { Downloads: 3, Uploads: 1 } && fixture.Uploaded!.SequenceEqual(fixture.Expected));
            Check(job.Outputs is OutputReceipt[] receipts && receipts is [{ TensorName: "t2" } result] &&
                result.Sha256 == Convert.ToHexStringLower(SHA256.HashData(fixture.Expected)));
        }
        Console.WriteLine("PASS empty, partial and full typed NPY uploads with verified receipts.");
    }
}
