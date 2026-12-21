SET NOCOUNT ON;
DECLARE @task uniqueidentifier = (SELECT Id FROM dbo.Tasks),
        @device uniqueidentifier = (SELECT Id FROM dbo.Devices WHERE ProviderUserId = N'legacy-provider'),
        @plan uniqueidentifier = NEWID(), @stage uniqueidentifier = NEWID(), @batch uniqueidentifier = NEWID(),
        @work uniqueidentifier = NEWID(), @now datetime2 = '2026-08-20T01:02:03.7654321';

INSERT dbo.ExecutionPlans (Id, TaskId, Status, SourceModelSha256, MicroBatchCount, CreatedAtUtc)
    VALUES (@plan, @task, 0, REPLICATE(N'c', 64), 1, @now);
INSERT dbo.ExecutionStages (Id, ExecutionPlanId, [Index], TopologyLevel, ModelBlobUri, ModelSha256,
                            ModelSizeBytes, EstimatedPeakMemoryBytes, InputNamesJson, OutputNamesJson,
                            PredecessorIndicesJson, IsTerminal)
    VALUES (@stage, @plan, 0, 0, N'https://example.invalid/synthetic.igt', REPLICATE(N'd', 64),
            1024, 4096, N'["input"]', N'["output"]', N'[]', 1);
INSERT dbo.Subtasks (Id, TaskId, ProviderUserId, DeviceId, Status, Progress, Params, ExecutionSpecJson, CreatedAt,
                     RequiresReassignment, BatchGroupId, ExecutionStageId, ClientRequestId, ShardCount, ShardIndex)
    VALUES (@work, @task, N'legacy-provider', @device, 1, 0, N'{}', N'{}', @now,
            0, @batch, @stage, N'synthetic-request', 1, 0);
INSERT dbo.ExecutionLeases (Id, SubtaskId, DeviceId, ProviderUserId, AcquiredAtUtc, ExpiresAtUtc, ReleasedAtUtc)
    VALUES (NEWID(), @work, @device, N'legacy-provider', @now, DATEADD(second, 30, @now), DATEADD(second, 29, @now)),
           (NEWID(), @work, @device, N'legacy-provider', DATEADD(second, 40, @now), DATEADD(second, 70, @now), NULL);
