internal static partial class TransferAudit
{
    private sealed partial class SpatialAudit
    {
        private async Task VerifyResumeAsync(byte[] expected, CancellationToken ct)
        {
            string root = Path.Combine(work.FullName, "replay");
            Task Run(params string[] options) => RunSpatialAsync(["--run-fixture", root, .. options], ct);
            await Run("--take", "0");
            if (!File.Exists(Path.Combine(root, "plan.json")) || Directory.GetDirectories(root).Length != 0)
                throw new InvalidDataException("A placement-only export materialized model data.");
            await Run("--resume", "--take", "2");
            string terminal = Path.Combine(root, "stage-2-0", "result.bin");
            if (File.Exists(terminal)) throw new InvalidDataException("Premature terminal stage.");

            await Reject("--resume", "--threads", "2");
            string activation = Path.Combine(root, "stage-0-0", "expected.activation");
            FlipLastByte(activation);
            await Reject("--resume");
            FlipLastByte(activation);

            await Run("--resume");
            byte[] actual = await File.ReadAllBytesAsync(terminal, ct);
            Compare(expected, actual);
            string digest = Path.Combine(root, "stage-2-0", "expected.ply.sha256");
            FlipLastByte(digest);
            await Reject("--resume");
            FlipLastByte(digest);
            await Run("--resume");
            Console.WriteLine("PASS interrupted image-to-3D run, changed plan, activation corruption and PLY digest checks.");
            await VerifyPreparedAsync(root, terminal, ct);

            async Task Reject(params string[] options)
            {
                try { await Run(options); }
                catch (InvalidDataException) { return; }
                throw new InvalidDataException("A modified staged export was accepted.");
            }

            static void FlipLastByte(string file)
            {
                using var stream = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                stream.Position = stream.Length - 1;
                byte value = checked((byte)stream.ReadByte());
                stream.Position--;
                stream.WriteByte((byte)(value ^ 1));
            }
        }

        private async Task VerifyPreparedAsync(string recording, string terminal, CancellationToken ct)
        {
            string references = work.CreateSubdirectory("references").FullName;
            string export = Path.Combine(work.FullName, "prepared");
            string boundary = "";
            for (int i = 0; i < 2; i++)
            {
                var capture = SpatialCapture.Open(recording, i);
                boundary = Path.Combine(references, $"{capture.Stage.First + capture.Stage.Count}.activation");
                File.Copy(Path.Combine(capture.Work, "expected.activation"), boundary);
            }
            File.Copy(terminal, Path.Combine(references, "result.ply"));
            await RunSpatialAsync(["--run-fixture", export, "--prepare", references], ct);
            for (int i = 0; i < 3; i++)
            {
                string directory = Path.Combine(export, $"stage-{i}-0");
                string expected = i < 2 ? "expected.activation" : "expected.ply.sha256";
                if (File.Exists(Path.Combine(directory, "receipt.json")) ||
                    Digest(Path.Combine(directory, expected)) != Digest(Path.Combine(recording, $"stage-{i}-0", expected)))
                    throw new InvalidDataException("A reference was changed or recorded as a computed result.");
            }
            File.WriteAllBytes(boundary, [1, 2, 3]);
            try { await RunSpatialAsync(["--run-fixture", export + "-bad", "--prepare", references], ct); }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
            {
                Console.WriteLine("PASS prepared independent boundaries, terminal SHA and rejected corrupt reference.");
                return;
            }
            throw new InvalidDataException("Accepted a corrupt reference for isolated replay.");
        }
    }
}
