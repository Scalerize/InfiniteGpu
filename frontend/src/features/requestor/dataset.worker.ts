import { inspectDataset } from "./datasetDigest";

self.onmessage = async (event: MessageEvent<{ file: File; jsonLines: boolean }>) => {
  try {
    const { file, jsonLines } = event.data;
    const digest = await inspectDataset(file, jsonLines, percent => self.postMessage({ percent }));
    self.postMessage({ digest });
  } catch (reason) {
    self.postMessage({ error: reason instanceof Error ? reason.message : "Couldn’t read this dataset." });
  }
};
