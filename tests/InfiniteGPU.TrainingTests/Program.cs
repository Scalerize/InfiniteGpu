using InfiniteGPU.TrainingTests;

if (args is ["--protocol-checks"])
    await TrainingPipeChecks.RunAsync();
else if (args is ["--sgd", var fixtures])
    await SgdArtifactTests.VerifyAsync(fixtures);
else if (args is ["--sgd-compiled", var compiled])
    await SgdArtifactTests.VerifyAsync(compiled, compile: true);
else if (args is ["--sgd-derived", var sources])
    await SgdArtifactTests.DeriveAsync(sources);
else if (args is ["--sgd-plan", var plans])
    await SgdPlanTests.VerifyAsync(plans);
else if (args is ["--sandbox-smoke"])
    await new TrainingSuite(Path.Combine(AppContext.BaseDirectory, "fixtures", "linear")).VerifySandboxAsync();
else if (args is ["--sandbox-lifetime"])
    await new TrainingSuite(Path.Combine(AppContext.BaseDirectory, "fixtures", "linear")).VerifyReleaseAsync();
else if (args is ["--bert", var directory, .. var parameters])
    await BertBenchmark.RunAsync(directory, parameters);
else if (args is ["--bert-quality", var model, var output, .. var options])
    await BertBenchmark.RunQualityAsync(model, output, options);
else if (args is ["--bert-warm", var training, var results, .. var trials])
    await BertBenchmark.RunWarmAsync(training, results, trials);
else if (args is ["--bert-sync" or "--bert-sync-warm", var source, var snapshots])
    await BertBenchmark.RunSynchronousAsync(source, snapshots, args[0] == "--bert-sync-warm");
else
    await new TrainingSuite(Path.Combine(AppContext.BaseDirectory, "fixtures", "linear"))
        .VerifyAsync(args.Length == 1 ? args[0] : null);
