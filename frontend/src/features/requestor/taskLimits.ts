// Used while connecting to an older API. New requests use the server's TaskLimits snapshot.
export const defaultTaskLimits = {
  pipelines: {
    maxLabels: 64, maxLabelCharacters: 100, maxWordBoxes: 512, maxWordBytes: 128,
    maxItems: 128, maxNewTokens: 8192, maxStages: 256,
  },
  language: {
    maxWorkers: 24, maxPromptBytes: 131072, maxContext: 32768, maxNewTokens: 4096,
    maxInferenceSequences: 128, maxDatasetMiB: 1024, maxTrainingSteps: 10000, maxSequencesPerStep: 32, maxAdapterRank: 64,
  },
  onnx: {
    maxModelMiB: 1536, maxExternalModelGiB: 0, maxInputMiB: 256, maxStages: 256, maxMicroBatches: 1024,
    maxStageRuns: 4096, maxItems: 1024, maxTrainingWorkers: 256,
    maxTensorTextMiB: 16, maxEpochs: 10000, maxLocalEpochs: 10000, maxGradientAccumulationSteps: 10000, maxTrainingSteps: 10000000,
  },
  inference: { maxBodyMiB: 4, maxBinaryFiles: 64 },
};

export type TaskLimits = typeof defaultTaskLimits;
export const generationLimit = (limits: TaskLimits, native: boolean) => native
  ? limits.language.maxNewTokens : limits.pipelines.maxNewTokens;
