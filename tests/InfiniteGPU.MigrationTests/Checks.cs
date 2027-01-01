namespace InfiniteGPU.MigrationTests;

internal static class Checks
{
    internal static async Task ReleaseAsync(LocalCatalog db, CancellationToken ct)
    {
        await using var connection = await db.ConnectAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            IF EXISTS (SELECT 1 FROM dbo.Tasks WHERE ToolPolicyJson IS NOT NULL OR ToolContextJson IS NOT NULL
                    OR ToolRootId IS NOT NULL OR PreviousToolTaskId IS NOT NULL)
                OR EXISTS (SELECT 1 FROM dbo.StudioTurns WHERE LatestTaskId IS NOT NULL OR Stopped = 1)
                THROW 51533, 'Historical conversations acquired tool state.', 1;
            IF EXISTS (SELECT 1 FROM dbo.RegistrationChallenges)
                THROW 51530, 'Historical accounts must not acquire registration challenges.', 1;
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.RegistrationChallenges')
                AND name = N'IX_RegistrationChallenges_ExpiresUtc' AND is_disabled = 0 AND is_unique = 0)
                THROW 51531, 'Missing registration challenge expiration index.', 1;
            IF EXISTS (SELECT 1 FROM dbo.ReviewRequests)
                THROW 51528, 'Unexpected account or moderation requests after migration.', 1;
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.ReviewRequests')
                AND name = N'IX_ReviewRequests_NextAttemptUtc_Id' AND has_filter = 1 AND is_disabled = 0)
                THROW 51529, 'Missing filtered index for pending cleanup.', 1;
            IF EXISTS (SELECT 1 FROM dbo.Tasks WHERE RegionExpiresAtUtc IS NOT NULL OR RegionMaxOutputBytes IS NOT NULL)
                OR EXISTS (SELECT 1 FROM dbo.RegionSessions)
                THROW 51527, 'Unexpected region reservations after migration.', 1;
            IF EXISTS (SELECT 1 FROM dbo.Tasks WHERE Personal = 1) OR EXISTS (SELECT 1 FROM dbo.Devices WHERE PersonalOnly = 1)
                THROW 51521, 'A historical task or device changed execution target.', 1;
            IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('dbo.Tasks')
                AND name = N'CK_Tasks_Personal' AND is_disabled = 0 AND is_not_trusted = 0)
                THROW 51522, 'The zero-cost rule for personal tasks must be enforced.', 1;
            IF EXISTS (SELECT 1 FROM dbo.Tasks WHERE SubmissionSha256 IS NOT NULL OR ResourceSafetyFactor <> 0.80)
                THROW 51501, 'Unexpected legacy task fingerprint or safety factor.', 1;
            IF EXISTS (SELECT 1 FROM dbo.Subtasks WHERE Cooperative <> 0 OR PreferredDeviceId IS NOT NULL)
                THROW 51502, 'Legacy work acquired cooperative flags.', 1;
            IF EXISTS (SELECT 1 FROM dbo.ExecutionPlans WHERE CompilerLeaseId IS NOT NULL OR SubmissionSha256 IS NOT NULL)
                THROW 51503, 'Legacy plans changed owners.', 1;
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.ExecutionPlans')
                AND name = N'MediaDecoderJson' AND is_nullable = 1 AND max_length = -1 AND TYPE_NAME(user_type_id) = N'nvarchar')
                THROW 51523, 'Missing nullable media decoder definition.', 1;
            IF EXISTS (SELECT 1 FROM dbo.ExecutionPlans WHERE MediaDecoderJson IS NOT NULL)
                THROW 51524, 'A historical plan acquired a media decoder.', 1;
            IF EXISTS (SELECT 1 FROM dbo.Subtasks WHERE PendingActivationId IS NOT NULL
                OR DirectActivationId IS NOT NULL OR ActivationOfferJson IS NOT NULL)
                THROW 51525, 'A historical job acquired an activation reservation.', 1;
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.Subtasks')
                AND name = N'IX_Subtasks_PendingActivationId' AND has_filter = 1 AND is_disabled = 0)
                THROW 51526, 'Missing filtered index for activation reservations.', 1;
            IF EXISTS (SELECT 1 FROM dbo.Payments WHERE RefundedAmount <> 0)
                THROW 51504, 'Legacy payment refund was invented.', 1;
            IF EXISTS (SELECT 1 FROM dbo.Settlements WHERE FundingTransferId IS NOT NULL OR ConnectedAccountId IS NOT NULL
                OR ReservedAtUtc IS NOT NULL OR ReleasedAtUtc IS NOT NULL)
                THROW 51505, 'Legacy settlement was incorrectly reserved or marked funded.', 1;
            IF EXISTS (SELECT 1 FROM dbo.Devices WHERE ProtocolVersion <> 0 OR SupportsLanguage <> 0
                OR LanguageCacheBytes <> 0 OR LanguageMemoryBytes <> 0 OR MemoryBandwidthGBps IS NOT NULL)
                THROW 51506, 'Legacy device declared unreported capabilities.', 1;
            IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE is_disabled = 1 OR is_not_trusted = 1)
                THROW 51507, 'A foreign key is disabled or not trusted.', 1;
            IF EXISTS (
                SELECT expected.tableName, expected.indexName
                FROM (VALUES
                    (N'Subtasks', N'IX_Subtasks_ExecutionStageId_BatchGroupId_ShardIndex'),
                    (N'ExecutionLeases', N'IX_ExecutionLeases_SubtaskId'),
                    (N'Payments', N'IX_Payments_StripeId'),
                    (N'Settlements', N'IX_Settlements_StripeTransferId'),
                    (N'Settlements', N'IX_Settlements_FundingTransferId'),
                    (N'NewsletterRegistrations', N'IX_NewsletterRegistrations_InitialContactId'),
                    (N'AcquisitionSession', N'IX_AcquisitionSession_CodeHash'),
                    (N'AcquisitionSession', N'IX_AcquisitionSession_UserId')
                ) AS expected(tableName, indexName)
                EXCEPT
                SELECT OBJECT_NAME(object_id), name FROM sys.indexes
                    WHERE is_unique = 1 AND is_disabled = 0 AND has_filter = 1
            ) THROW 51508, 'One or more filtered unique indexes are missing.', 1;
            IF EXISTS (SELECT 1 FROM dbo.AcquisitionSession)
                THROW 51520, 'Legacy users should not acquire ad tracking consent.', 1;
            IF COL_LENGTH('dbo.Tasks', 'SubmissionSha256') <> 128
                THROW 51509, 'Unexpected task fingerprint width.', 1;
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.NewsletterRegistrations')
                AND name = N'IX_NewsletterRegistrations_NextAttemptUtc_UserId'
                AND has_filter = 1 AND is_disabled = 0)
                THROW 51510, 'The filtered registration queue index is missing.', 1;
            IF EXISTS (SELECT 1 FROM dbo.NewsletterRegistrations)
                THROW 51511, 'Migration queued historical accounts for the newsletter.', 1;
            """;
        await command.ExecuteNonQueryAsync(ct);
    }

    internal static async Task NewsletterAsync(LocalCatalog db, CancellationToken ct)
    {
        await using var connection = await db.ConnectAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @now datetime2 = SYSUTCDATETIME();
            INSERT dbo.NewsletterRegistrations
                (UserId, CreatedUtc, ConsentUtc, Attempts, NextAttemptUtc, LeaseId, SucceededUtc, InitialContactId)
            VALUES (N'legacy-provider', @now, @now, 2, DATEADD(second, 90, @now), NEWID(), NULL, NULL),
                   (N'legacy-requester', @now, NULL, 1, NULL, NULL, @now, NEWID());
            """;
        Require(await command.ExecuteNonQueryAsync(ct) == 2);

        command.CommandText = """
            UPDATE dbo.NewsletterRegistrations
            SET InitialContactId = (SELECT InitialContactId FROM dbo.NewsletterRegistrations WHERE UserId = N'legacy-requester')
            WHERE UserId = N'legacy-provider';
            """;
        try
        {
            await command.ExecuteNonQueryAsync(ct);
            throw new InvalidOperationException("Two registrations acquired the same initial contact.");
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627 &&
            ex.Message.Contains("IX_NewsletterRegistrations_InitialContactId", StringComparison.Ordinal)) { }
    }

    internal static async Task IndexEnforcementAsync(LocalCatalog db, CancellationToken ct)
    {
        // This column is new. Historical rows are all null, so verify uniqueness by transactional insert.
        await using var connection = await db.ConnectAsync(ct);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT dbo.Settlements (Id, UserId, Amount, Status, BankAccountDetails, FundingTransferId)
                VALUES (NEWID(), N'legacy-provider', 31, 0, N'', N'tr_synthetic'),
                       (NEWID(), N'legacy-requester', 32, 0, N'', N'tr_synthetic');
            """;
        try
        {
            await command.ExecuteNonQueryAsync(ct);
            throw new InvalidOperationException("The same funding transfer was accepted twice.");
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627 &&
            ex.Message.Contains("IX_Settlements_FundingTransferId", StringComparison.Ordinal)) { }
        await tx.RollbackAsync(ct);
    }
}
