import { inspectDataset } from "./datasetDigest";

self.onmessage = async (event: MessageEvent<{ file: File; jsonLines: boolean; maxDatasetMiB: number }>) => {
  try {
    const { file, jsonLines, maxDatasetMiB } = event.data;
    const digest = await inspectDataset(file, jsonLines, percent => self.postMessage({ percent }), maxDatasetMiB * 1048576);
    self.postMessage({ digest });
  } catch (reason) {
    self.postMessage({ error: reason instanceof Error ? reason.message : "Couldn’t read this dataset." });
  }
};
