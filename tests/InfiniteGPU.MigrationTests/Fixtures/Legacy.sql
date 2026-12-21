SET NOCOUNT ON;
DECLARE @requester nvarchar(450) = N'legacy-requester', @provider nvarchar(450) = N'legacy-provider',
        @inactive nvarchar(450) = N'legacy-inactive', @now datetime2 = '2026-03-16T04:05:06.1234567',
        @device uniqueidentifier = NEWID(), @task uniqueidentifier = NEWID(), @subtask uniqueidentifier = NEWID();

INSERT dbo.AspNetUsers
    (Id, FirstName, LastName, IsActive, ResourceCapabilities, Balance, StripeConnectedAccountId,
     StripeExternalAccountId, Country, UserName, NormalizedUserName, Email, NormalizedEmail,
     EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumber, PhoneNumberConfirmed,
     TwoFactorEnabled, LockoutEnd, LockoutEnabled, AccessFailedCount, Phone, Address_Line1,
     Address_Line2, Address_City, Address_State, Address_PostalCode, Address_Country, DateOfBirth)
VALUES
    (@requester, N'Élise', N'Synthetic', 1, NULL, 124.876543, NULL, NULL, N'FR',
     N'one@example.invalid', N'ONE@EXAMPLE.INVALID', N'one@example.invalid', N'ONE@EXAMPLE.INVALID',
     1, @passwordHash, N'requester-security', N'requester-revision', NULL, 0,
     0, NULL, 1, 0, NULL, N'Rue de test', N'Bâtiment B', N'Chambéry', NULL, N'73000', N'FR', '1993-07-14'),
    (@provider, N'Synthetic', N'提供者', 1, N'{"cpu":12}', 75.000002, N'acct_simulated', N'ba_simulated', N'US',
     N'two@example.invalid', N'TWO@EXAMPLE.INVALID', N'two@example.invalid', N'TWO@EXAMPLE.INVALID',
     1, @passwordHash, N'provider-security', N'provider-revision', N'+12025550123', 1,
     1, NULL, 1, 2, N'+12025550123', NULL, NULL, NULL, NULL, NULL, NULL, NULL),
    (@inactive, NULL, NULL, 0, NULL, -0.000001, NULL, NULL, NULL,
     N'three@example.invalid', N'THREE@EXAMPLE.INVALID', NULL, NULL,
     0, NULL, NULL, N'legacy-revision', NULL, 0,
     0, '2027-01-02T03:04:05+04:00', 1, 5, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL);

INSERT dbo.AspNetRoles (Id, [Name], NormalizedName, ConcurrencyStamp)
    VALUES (N'synthetic-role', N'Test', N'TEST', N'test-role-version');
INSERT dbo.AspNetRoleClaims (RoleId, ClaimType, ClaimValue)
    VALUES (N'synthetic-role', N'test', N'role');
INSERT dbo.AspNetUserRoles (UserId, RoleId) VALUES (@requester, N'synthetic-role');
INSERT dbo.AspNetUserClaims (UserId, ClaimType, ClaimValue)
    VALUES (@requester, N'test', N'claim'), (@provider, N'test', NULL);
INSERT dbo.AspNetUserLogins (LoginProvider, ProviderKey, ProviderDisplayName, UserId)
    VALUES (N'synthetic', N'local-key', N'Local', @provider);
INSERT dbo.AspNetUserTokens (UserId, LoginProvider, [Name], [Value])
    VALUES (@provider, N'synthetic', N'test', N'dummy');
INSERT dbo.ApiKeys (Id, UserId, Prefix, Description, IsActive, [Key], CreatedAtUtc, LastUsedAtUtc)
    VALUES (NEWID(), @requester, N'pk-active', N'Active', 1, @activeKey, @now, DATEADD(second, 30, @now)),
           (NEWID(), @requester, N'pk-previous', NULL, 0, N'disabled-fixture', @now, NULL),
           (NEWID(), @provider, N'pk-provider', NULL, 1, N'provider-fixture', @now, NULL);

INSERT dbo.Devices (Id, DeviceIdentifier, ProviderUserId, DisplayName, IsConnected, CreatedAtUtc, LastSeenAtUtc)
    VALUES (@device, N'workstation', @provider, N'Workstation', 0, @now, @now),
           (NEWID(), N'workstation', @requester, N'Same identifier on another account', 0, @now, NULL);
INSERT dbo.DeviceModelCaches (Id, DeviceId, ModelUrl, CachedAtUtc, LastAccessedAtUtc)
    VALUES (NEWID(), @device, N'https://example.invalid/synthetic.onnx', @now, @now);

INSERT dbo.Tasks (Id, UserId, Name, [Type], OnnxModelBlobUri, Status, FillBindingsViaApi, EstimatedCost,
                  CreatedAt, CompletedAt, CompletionPercent, EvalModelBlobUri, CheckpointBlobUri, OptimizerModelBlobUri)
    VALUES (@task, @requester, N'Validation locale', 0, N'https://example.invalid/synthetic.onnx', 3, 0,
            1.24, @now, DATEADD(second, 20, @now), 100.00, N'eval', N'checkpoint', N'optimizer');
INSERT dbo.Subtasks (Id, TaskId, ProviderUserId, DeviceId, Status, Progress, Params, ExecutionSpecJson,
                     ExecutionStateJson, ResultData, CreatedAt, StartedAt, CompletedAt, DurationSeconds, CostUsd, RequiresReassignment)
    VALUES (@subtask, @task, @provider, @device, 3, 100, N'{"test":true}', N'{}', N'{}', N'{"result":"é"}',
            @now, DATEADD(second, 7, @now), DATEADD(second, 20, @now), 13.00, 0.002600, 0),
           (NEWID(), @task, NULL, NULL, 0, 0, N'{}', N'{}', NULL, NULL, @now, NULL, NULL, NULL, NULL, 0);
INSERT dbo.TaskInferenceBindings (Id, TensorName, PayloadType, Payload, FileUrl, TaskId)
    VALUES (NEWID(), N'test/input', 1, REPLICATE(CAST(N'µ' AS nvarchar(max)), 5000), NULL, @task);
INSERT dbo.TaskOutputBindings (Id, TensorName, PayloadType, FileFormat, FileUrl, TaskId)
    VALUES (NEWID(), N'test/output', 1, N'json', N'https://example.invalid/synthetic.json', @task);
INSERT dbo.SubtaskTimelineEvents (Id, SubtaskId, EventType, Message, MetadataJson, CreatedAtUtc)
    VALUES (NEWID(), @subtask, N'Assigned', NULL, N'{}', @now),
           (NEWID(), @subtask, N'Completed', N'Fini', N'{"status":"ok"}', DATEADD(second, 20, @now));
INSERT dbo.Payments (Id, UserId, Amount, StripeId, Status, CreatedAtUtc, UpdatedAtUtc, SettledAtUtc)
    VALUES (NEWID(), @requester, 150.25, N'pi_synthetic', 1, @now, @now, @now),
           (NEWID(), @requester, 10.00, N'', 0, @now, NULL, NULL),
           (NEWID(), @provider, 12.00, N'', 2, @now, NULL, NULL);
INSERT dbo.Settlements (Id, UserId, Amount, Status, BankAccountDetails, StripeTransferId, FailureReason, CreatedAtUtc, CompletedAtUtc)
    VALUES (NEWID(), @provider, 30.00, 2, N'synthetic only', N'po_synthetic', NULL, @now, @now),
           (NEWID(), @provider, 40.00, 0, N'', NULL, NULL, @now, NULL),
           (NEWID(), @provider, 50.00, 3, N'', N'', N'Simulated error', @now, NULL),
           (NEWID(), @requester, 60.00, 0, N'', N'', NULL, @now, NULL);
INSERT dbo.Earnings (Id, ProviderUserId, TaskId, SubtaskId, Amount, Status, CreatedAtUtc, PaidAtUtc)
    VALUES (NEWID(), @provider, @task, @subtask, 0.002600, 1, @now, @now);
INSERT dbo.Withdrawals (Id, RequestorUserId, TaskId, SubtaskId, Amount, Status, CreatedAtUtc, SettledAtUtc)
    VALUES (NEWID(), @requester, @task, @subtask, 0.003120, 1, @now, @now);
