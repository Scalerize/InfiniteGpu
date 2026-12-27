"""Small offline consistency checks for the profile reader."""

import unittest

from summarize_matrix import ProfileError, completed, kernel_profile, native_transport, parse_pc, validate_totals


class ProfileTests(unittest.TestCase):
    def setUp(self):
        self.metrics = ("rank=1 pid=101 local=True model=sample split=Inputs wallMs=80.3 "
                        "runs=2 meanMs=30.00 maxMs=40.00 compileMs=2.00 readBytes=12 "
                        "writeBytes=18 peakBytes=300 workerPeakBytes=134 samples=5 "
                        "gets=3 puts=3 desktopCpuMs=32.4 desktopAlloc=220 leaseMs=20/40")
        self.interval = (
            "\nVerified intervals, groups=2, programs=2, batches=3, logicalBytes=59, storedBytes=32, "
            "avoidedUploadBytes=27, peak=70.\n"
            "Verified replayed stage, one receipt per lease and no transfer charge.\n"
            "Verified generated_ids [5,4], max absolute error 0.\n"
            "Verified generated_length [5], max absolute error 0.\n"
            "PASS inference generation-causal split=Intervals2, 9 runs, 4 cross-PC links, batch=3.\n"
        )

    def test_measurement_availability_and_intervals(self):
        previous = parse_pc(self.metrics, "sample", "Inputs")
        self.assertIsNone(previous["cachePeakBytes"])
        self.assertIsNone(previous["vramBytes"])
        updated = parse_pc(self.metrics + " cachePeakBytes=0 rangeBytes=8 ranges=2 duplicateBytes=4",
                           "sample", "Inputs")
        self.assertEqual(updated["cachePeakBytes"], 0)
        self.assertEqual(updated["duplicateBytes"], 4)
        self.assertEqual(updated["leaseMs"], [20, 40])
        result = completed("generation-causal", "Intervals2", self.interval)
        self.assertEqual(result["avoidedUploadBytes"], 27)

    def test_numeric_input_bytes_do_not_count_a_partial_file_twice(self):
        current = (" npyLogicalBytes=15 npyBytes=10 npyFiles=1 npyGets=2"
                   " npyRanges=2 npyPrefixBytes=3")
        self.assertIsNone(parse_pc(self.metrics, "sample", "Inputs")["npyBytes"])
        row = parse_pc(self.metrics + current, "sample", "Inputs")
        self.assertEqual(row["npyLogicalBytes"] - row["npyBytes"], 5)
        for before, after in (("npyLogicalBytes=15", "npyLogicalBytes=9"), ("npyFiles=1", "npyFiles=3"),
                              ("npyBytes=10", "npyBytes=13"), ("npyRanges=2", "npyRanges=0"),
                              ("npyGets=2", "npyGets=4"), (" npyPrefixBytes=3", "")):
            with self.subTest(before=before), self.assertRaises(ProfileError):
                parse_pc(self.metrics + current.replace(before, after), "sample", "Inputs")

    def test_incomplete_or_inconsistent_measurements(self):
        for before, after in (("20/40", "30"), ("20/40", "20/nan"), ("30.00", "28.00"), ("40.00", "45"),
                              ("samples=5", "samples=0"), ("readBytes=12", "readBytes=-12")):
            with self.subTest(before=before), self.assertRaises(ProfileError):
                parse_pc(self.metrics.replace(before, after), "sample", "Inputs")
        with self.assertRaises(ProfileError):
            parse_pc(self.metrics + " rangeBytes=7 ranges=2 duplicateBytes=8", "sample", "Inputs")

    def test_native_leases_and_observer_scope(self):
        body = (
            "\nVerified native grants, total=9, personal=6, compiler=2, dataOnly=True, captureAbsent=True.\n"
            "Verified process samples, total=134, python=0.\n"
        )
        self.assertIsNone(native_transport("", 9, 7, 5, 134, False)["captureAbsent"])
        self.assertTrue(native_transport(body, 9, 7, 5, 134, True)["captureAbsent"])
        for before, after in (("9,", "8,"), ("compiler=2", "compiler=1"), ("personal=6", "personal=4"),
                              ("134", "135"), ("python=0", "python=1"), ("dataOnly=True", "dataOnly=False"),
                              ("Absent=True", "Absent=False"), (body, "")):
            with self.subTest(before=before), self.assertRaises(ProfileError):
                native_transport(body.replace(before, after), 9, 7, 5, 134, True)

    def test_compiler_cannot_escape_an_exclusive_scope(self):
        evidence = (
            "\nVerified native grants, total=9, personal={}, compiler=2, dataOnly=True, captureAbsent=True.\n"
            "Verified process samples, total=2, python=0.\n"
        )
        for local, personal, wrong in ((0, 0, 1), (7, 9, 8)):
            self.assertEqual(native_transport(evidence.format(personal), 9, 7, local, 2, True)["personalGrants"],
                             personal)
            with self.assertRaises(ProfileError):
                native_transport(evidence.format(wrong), 9, 7, local, 2, True)

    def test_kernel_capability_follows_every_lease(self):
        body = "\nVerified kernel profile, operators=9, types=130, grants=10.\n"
        self.assertIsNone(kernel_profile("generation-audio", "", 10, False)["profiledGrants"])
        self.assertIsNone(kernel_profile("frozen-text", "", 10, True)["profiledGrants"])
        self.assertEqual(kernel_profile("generation-audio", body, 10, True)["profiledGrants"], 10)
        self.assertEqual(kernel_profile("recurrence", body.replace("=9", "=8"), 10, True)["kernelOperators"], 8)
        for before, after in (("=9", "=8"), ("=9", "=1"), ("=130", "=2"), ("=130", "=128"), ("=10", "=9"),
                              (body, ""), (body, body + body)):
            with self.subTest(before=before), self.assertRaises(ProfileError):
                kernel_profile("generation-image", body.replace(before, after), 10, True)

    def test_quantized_projection_has_one_packed_table_in_the_plan(self):
        body = (
            "\nVerified kernel profile, operators=320, types=2, grants=13.\n"
            "Verified four-bit program, packed=224, copies=1, bands=1, dense=2, hashes=4.\n"
            "Verified scores [7,4,32], max absolute error 2.98E-8.\n"
            "PASS inference quantized split=InputTensor, 12 runs, 4 cross-PC links, batch=3.\n"
        )
        self.assertEqual(kernel_profile("quantized", body, 13, True)["kernelTypes"], 2)
        self.assertEqual(completed("quantized", "InputTensor", body)["packedBytes"], 224)
        larger = body.replace("=224", "=1792").replace("bands=1, dense=2", "bands=2, dense=1")
        larger = larger.replace("quantized split", "quantized-packed split")
        self.assertEqual(completed("quantized-packed", "InputTensor", larger)["packedProducts"], 2)
        cpu = larger.replace("quantized-packed split", "quantized-packed-cpu split") + (
            "Verified CPU extension, opset=26, runtime=1.32.0, programs=4, grants=13.\n")
        self.assertEqual(completed("quantized-packed-cpu", "InputTensor", cpu)["cpuGrants"], 13)
        for before, after in (("opset=26", "opset=25"), ("runtime=1.32.0", "runtime=1.24.4"),
                              ("programs=4", "programs=3"), ("grants=13", "grants=12")):
            with self.subTest(before=before), self.assertRaises(ProfileError):
                completed("quantized-packed-cpu", "InputTensor", cpu.replace(before, after))
        with self.assertRaises(ProfileError):
            completed("quantized-packed", "InputTensor", larger.replace("bands=2", "bands=1"))
        with self.assertRaises(ProfileError):
            kernel_profile("quantized", body.replace("=320", "=64"), 13, True)
        for before, after in (("=224", "=448"), ("copies=1", "copies=2"), ("dense=2", "dense=1"),
                              ("=4.", "=5."), ("2.98E-8", "1.1E-6"), ("12 runs", "11 runs")):
            with self.subTest(before=before), self.assertRaises(ProfileError):
                completed("quantized", "InputTensor", body.replace(before, after))

    def test_invalid_recurrence_evidence(self):
        for before, after in (("groups=2", "groups=3"), ("programs=2", "programs=3"), ("9 runs", "8 runs"),
                              ("=59,", "=58,"), ("replayed stage", "replayed commit"), ("error 0", "error 1")):
            with self.subTest(before=before), self.assertRaises(ProfileError):
                completed("generation-causal", "Intervals2", self.interval.replace(before, after))

    def test_image_generation_keeps_all_identifiers_and_lengths(self):
        body = self.interval.replace("generation-causal", "generation-image").replace("[5,4]", "[5,7]")
        self.assertEqual(completed("generation-image", "Intervals2", body)["maxAbsoluteError"], 0)
        for before, after in (("generated_length", "generated_ids"), ("[5,7]", "[1,7]"),
                              ("[5]", "[4]"), ("[5,7]", "[5,0]")):
            with self.subTest(before=before), self.assertRaises(ProfileError):
                completed("generation-image", "Intervals2", body.replace(before, after))

    def test_invariant_transfer_alone_is_not_a_state_migration(self):
        body = self.interval.replace("generation-causal", "recurrence-migration").replace("batches=3", "batches=1")
        body = body.replace("9 runs", "3 runs").replace("batch=3", "batch=1")
        body += "Verified state transfers, seedMoves=1, intervalMoves=1.\n"
        result = completed("recurrence-migration", "Intervals2", body)
        self.assertEqual(result["intervalMoves"], 1)
        with self.assertRaises(ProfileError):
            completed("recurrence-migration", "Intervals2", body.replace("intervalMoves=1", "intervalMoves=0"))

    def test_whole_process_counters_match_all_intervals(self):
        rows = [dict(split=name, optimizerSteps=0) for name in ("Inputs", "Intervals2", "Intervals3")]
        pcs = [parse_pc(self.metrics, "sample", "Inputs")] * 3
        final = ("PID 101: 6 inference jobs, 0 trainers, 0 reducers, 0 gradient commits, 2 process starts, "
                 "3 model changes, 1 session reuses, 36 B read, 54 B written.")
        validate_totals("recurrence", rows, pcs, final)
        for before, after in (("1 session", "2 session"), ("36 B", "37 B"), ("0 gradient", "1 gradient")):
            with self.subTest(before=before), self.assertRaises(ProfileError):
                validate_totals("recurrence", rows, pcs, final.replace(before, after))

    def test_sgd_contributions_must_match_each_rank_and_one_commit(self):
        body = (
            "\nVerified replayed commit, one receipt per lease and no transfer charge.\n"
            "Verified matching stages, repeats=2, materializedBytes=1024.\n"
            "Verified SGD partition, batches=3, samples=4, rows=1/1/2.\n"
            "Verified delivered checkpoint, bytes=172.\n"
            "PASS training frozen-text split=InputLayers, 2 updates, 18 runs, 4 cross-PC links, "
            "max parameter error 1.12E-008, exact frozen checkpoint restart.\n"
        )
        self.assertEqual(completed("frozen-text", "InputLayers", body)["sampleCounts"], "1/1/2")
        for before, after in (("1/1/2", "1/2/1"), ("samples=4", "samples=5"), ("bytes=172", "bytes=0"),
                              ("replayed commit", "replayed stage")):
            with self.subTest(before=before), self.assertRaises(ProfileError):
                completed("frozen-text", "InputLayers", body.replace(before, after))


if __name__ == "__main__":
    unittest.main()
