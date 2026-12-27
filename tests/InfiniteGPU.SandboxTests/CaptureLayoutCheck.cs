using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Desktop.Services;

internal static class CaptureLayoutCheck
{
    internal static void Run(string package)
    {
        VerifyFailureModes();
        string index = Path.Combine(package, "runtime.index");
        for (int pass = 1; pass <= 2; pass++)
        {
            var elapsed = Stopwatch.StartNew();
            string python = CaptureImage.OpenLayout(index, null, default);
            if (python != Path.Combine(package, "Runtime", "python.exe"))
                throw new InvalidDataException("Incorrect capture interpreter.");
            Console.WriteLine($"Verified installed layout, pass {pass}, {elapsed.ElapsedMilliseconds} ms.");
        }
    }

    private static void VerifyFailureModes()
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Layout-");
        try
        {
            var runtime = temp.CreateSubdirectory("Runtime");
            var proof = new StringBuilder();
            foreach (string file in new[] { "desktop.py", "python.exe", "python312.dll", "python312._pth" })
            {
                var bytes = Encoding.ASCII.GetBytes(file);
                File.WriteAllBytes(Path.Combine(runtime.FullName, file), bytes);
                proof.AppendLine($"{Convert.ToHexStringLower(SHA256.HashData(bytes))} {bytes.Length} {file}");
            }
            string index = Path.Combine(temp.FullName, "runtime.index");
            Write(proof.ToString());
            _ = CaptureImage.OpenLayout(index, null, default);
            string staging = temp.CreateSubdirectory("Copy").FullName;
            _ = CaptureImage.OpenLayout(index, staging, default);
            string shadow = Path.Combine(runtime.FullName, "random.py");
            File.WriteAllText(shadow, "extra");
            Reject();
            File.Delete(shadow);
            string script = Path.Combine(runtime.FullName, "desktop.py");
            File.WriteAllText(script, "unexpected");
            Reject();
            File.WriteAllText(script, "desktop.py");
            File.AppendAllText(index, "\n");
            Reject();
            Write(proof.ToString() + proof);
            Reject();
            Write(proof.ToString());
            File.Delete(script);
            Reject();

            void Write(string text)
            {
                byte[] contents = Encoding.UTF8.GetBytes(text);
                File.WriteAllBytes(index, contents);
                File.WriteAllText(Path.ChangeExtension(index, ".sha256"), Convert.ToHexStringLower(SHA256.HashData(contents)));
            }

            void Reject()
            {
                try { _ = CaptureImage.OpenLayout(index, null, default); }
                catch (InvalidDataException) { return; }
                throw new InvalidOperationException("Accepted an invalid capture image.");
            }
        }
        finally { temp.Delete(true); }
    }
}
