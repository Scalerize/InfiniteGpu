using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        // Dry runs only. Copy the registered device after all non-memory filters. Keep
        // its disk, bandwidth, network, protocol and cache state for every point.
        private static string[] CompareSingleCapacity(WaitingPipelineSpec pending, PipelineBundle bundle,
            PipelineDevice registered, PipelineSchedule? reference)
        {
            var job = pending.Pipeline;
            var selected = bundle.ForTask(job.Pipeline, job.MaxNewTokens);
            var layout = Present(selected.Layout).ForProgram(selected.Program);
            var policy = pending.DeferredPipeline.Policy;
            long fixedDisk = CatalogFixedDisk(pending);
            var results = new List<string>();
            foreach (int free in new[] { 1, 2, 4, 8, 12, 14, 28 })
            {
                int installed = free == 28 ? 32 : 16;
                var pc = registered with { MemoryBytes = (long)(free * GiB * PipelineSchedule.Safety) };
                string label = FormattableString.Invariant(
                    $"    THEORY {job.Pipeline} installedGiB={installed} freeGiB={free} usable={pc.MemoryBytes} disk={pc.DiskBytes}");
                PipelineSchedule plan;
                try { plan = Present(PipelineSchedule.Refit(pending, bundle, [pc], 1)); }
                catch (StageCapacityException error)
                {
                    var block = error.Stage.Range;
                    block.Validate(layout.Blocks.Length);
                    Require(error.MaximumMemory <= pc.MemoryBytes && error.MaximumDisk <= pc.DiskBytes &&
                        (error.Stage.MemoryBytes > error.MaximumMemory || error.RequiredDisk > error.MaximumDisk));
                    Require(free != 14 || reference == null);
                    results.Add($"{label} unavailable blocks=[{block.Start},{block.End}) " +
                        $"needs={error.Stage.MemoryBytes} disk_needed={error.RequiredDisk}");
                    continue;
                }
                catch (StageLimitException)
                {
                    Require(free != 14 || reference == null);
                    results.Add($"{label} unavailable exceeds_max_stages={policy.MaxStages}");
                    continue;
                }

                int tile = plan.ExecutionLimits.PrefillChunkTokens;
                Require(free > 1 && tile >= 1 && tile <= policy.PrefillChunkTokens &&
                    plan.Stages.Length >= 1 && plan.Stages.Length <= policy.MaxStages &&
                    plan.Preferences.Length == plan.Stages.Length && plan.Preferences.All(id => id == pc.Id) &&
                    new PipelinePartition(plan.Stages).ValidateStages() == layout.Blocks.Length);
                if (free == 14)
                    Require(pc == registered && reference != null && plan.Stages.SequenceEqual(reference.Stages) &&
                        plan.Preferences.SequenceEqual(reference.Preferences) &&
                        tile == reference.ExecutionLimits.PrefillChunkTokens);
                var spans = new List<string>();
                int projected = 0, filters = 0;
                long maxMatrixTile = 0;
                foreach (var stage in plan.Stages)
                {
                    Require(stage.MemoryBytes is > 0 && stage.MemoryBytes <= pc.MemoryBytes &&
                        stage.DownloadBytes >= 0 && checked(fixedDisk + stage.DownloadBytes) <= pc.DiskBytes &&
                        stage.MatrixWorkspaceBytes >= 0 && stage.MatrixWorkspaceBytes <= stage.MemoryBytes &&
                        stage.MatrixWorkspaceBytes <= ((long)policy.MatrixWorkspaceMiB << 20) && stage.StreamFromBytes >= 0);
                    var range = new LayerRange(stage.First, stage.Count);
                    string span = $"[{range.Start},{range.End})";
                    if (stage.Tensor is { } section)
                        span += $"/{(section.Attention ? "attention" : "ffn")}[{section.First},{section.First + section.Count})";
                    if (stage.StreamFromBytes > 0)
                    {
                        Require(stage.MatrixWorkspaceBytes == 0);
                        int before = projected;
                        foreach (var matrix in layout.Projections)
                        {
                            if (matrix.Bytes < stage.StreamFromBytes || !matrix.In(range, layout.Network)) continue;
                            projected++;
                            // Convolution tiles depend on the live output plane. Report their
                            // count separately from the known buffer bound for row projections.
                            if (matrix.Filters > 0) { filters++; continue; }
                            Require(matrix.Tile > 0 && matrix.Tile <= stage.MemoryBytes);
                            maxMatrixTile = Math.Max(maxMatrixTile, matrix.Tile);
                        }
                        Require(projected > before);
                        span += $"/stream>={stage.StreamFromBytes}B({projected - before})";
                    }
                    spans.Add(span);
                }
                results.Add($"{label} fits stages={plan.Stages.Length} peak={plan.PeakBytes} " +
                    $"disk_peak={fixedDisk + plan.Stages.Max(s => s.DownloadBytes)} prefill_tile_tokens={tile} " +
                    $"streamed_stages={plan.Stages.Count(s => s.StreamFromBytes > 0)} " +
                    $"streamed_projections={projected} filters={filters} matrix_tile_bytes={maxMatrixTile} " +
                    $"blocks={string.Join(" ", spans)}");
            }
            return results.ToArray();
        }
    }
}
