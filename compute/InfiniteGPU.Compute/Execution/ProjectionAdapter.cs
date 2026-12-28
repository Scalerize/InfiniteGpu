namespace InfiniteGPU.Compute.Execution;

/// <summary>Local host to isolated worker only. Never sourced from model parameters or the lease.</summary>
public sealed record ProjectionAdapter(long Luid, long BudgetBytes, bool Automatic);
