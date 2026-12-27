import { host, type Platform } from "../host.ts";
import { isKernelProfile, type KernelProfile } from "../kernelProfile.ts";
import { isVersion, newerThan } from "../desktopVersion.ts";
import { inspectedImage } from "../encodedImage.ts";
import { UnsupportedOnnxPortError } from "../onnxPorts.ts";

type DesktopBridgeHandler<T = unknown> = (payload: T) => void;

interface DesktopBridgeApi {
  invoke<T = unknown>(methodName: string, payload?: unknown): Promise<T>;
  emit(eventName: string, payload?: unknown): void;
  on<T = unknown>(eventName: string, handler: DesktopBridgeHandler<T>): void;
  off<T = unknown>(eventName: string, handler: DesktopBridgeHandler<T>): void;
  getDeviceIdentifier(): Promise<string | null>;
}

export interface HardwareMetrics {
  timestamp: string | null;
  calibratedAt: string | null;
  measured: boolean;
  cpuGflops: number | null;
  gpuGflops: number | null;
  npuName: string | null;
  npuProvider: string | null;
  npuGflops: number | null;
  networkUplinkMbps: number | null;
  cpuCores: number | null;
  cpuFrequencyGhz: number | null;
  videoMemoryAvailable: number | null;
  videoMemoryBudgetGb: number | null;
  gpuName: string | null;
  gpuVendor: string | null;
  memoryTotalGb: number | null;
  memoryAvailableGb: number | null;
  networkDownlinkMbps: number | null;
  networkLatencyMs: number | null;
  storageFreeGb: number | null;
  storageTotalGb: number | null;
}

export interface OnnxPort {
  name: string;
  shared?: boolean;
  encodedImage?: true;
  dataType?: string;
  /** Unknown axes are -1. A scalar has shape [] and unknown rank has no shape. */
  shape?: number[];
}

export interface OnnxModelParseResult {
  inputs: OnnxPort[];
  outputs: OnnxPort[];
  parameters?: string[];
  kernelProfile?: KernelProfile;
}

export interface TrainingObjective {
  kind: "mse" | "crossEntropy" | "loss";
  output: string;
  target?: string;
  parameters: string[];
}

export interface TrainingImport {
  taskId: string;
  subtaskId?: string;
  maxModelMiB: number;
  maxExternalModelGiB?: number;
  checkpoint?: { model: string; file: string; revision?: string };
  personal: boolean;
  objective: TrainingObjective;
  sourceSha256?: string;
  partition?: boolean;
  tensorParallel?: boolean;
}

export interface CapturedSgd {
  manifestUrl: string;
  manifestSha256: string;
  programUrl: string;
  programSha256: string;
  trainingUrl: string;
  tensorParallel: boolean;
  loss: string;
  gradients: string[];
  graphSha256: string;
  checkpointSha256: string;
  checkpointBytes: number;
  weights?: {
    repository: string;
    revision: string;
    file: string;
    digest: string;
    graphBytes: number;
    weightBytes: number;
    captured: true;
    weightOrigins?: string[];
  };
}

export interface PreparedTraining {
  signature: OnnxModelParseResult;
  sourceSha256: string;
  objective?: TrainingObjective;
  revision?: string;
  baseModel?: string;
  frozenBytes?: number;
  modelUrl?: string;
  optimizerModelUrl?: string;
  checkpointUrl?: string;
  capturedSgd?: CapturedSgd | null;
}

export function verifyTraining(result: unknown, request: TrainingImport): PreparedTraining {
  const prepared = result as Partial<PreparedTraining> | null;
  if (!isSignature(prepared?.signature) || !/^[0-9a-f]{64}$/.test(prepared?.sourceSha256 ?? "") ||
      (request.subtaskId && request.sourceSha256 !== prepared?.sourceSha256))
    throw new Error("Could not verify the training files. Review your model again.");
  return prepared as PreparedTraining;
}

export interface SharingPreferences {
  ramGiB: number;
  cacheGiB: number;
  threads: number;
  direct: boolean;
  accelerators: boolean;
  minimumGrossHourly: number;
}

export interface SharingChange {
  enabled: boolean;
  generation: number;
  preferences?: SharingPreferences;
}

export const suspensionNotices = {
  background: "Sharing is paused. Keep InfiniteGPU open to resume.",
  battery: "Sharing is paused until your battery level recovers.",
  charging: "Connect a charger to resume sharing.",
  temperature: "Sharing will resume once your phone cools down.",
  network: "Connect to Wi-Fi to resume sharing.",
} as const;

interface SharingReply extends SharingPreferences {
  suspensionReason?: keyof typeof suspensionNotices | null;
  signedIn: boolean;
  enabled: boolean;
  connected: boolean;
  completedLastHour: number;
  generation: number;
  configured: boolean;
  firstSetup?: boolean;
  capacity: { ramGiB: number; cacheGiB: number; threads: number; ready?: boolean };
}

export interface SharingStatus extends SharingReply {
  capacity: Required<SharingReply["capacity"]>;
}

interface HardwareMetricsRaw extends Partial<Record<keyof HardwareMetrics, unknown>> {
  npuVerified?: boolean;
  timestamp?: string | Date;
  metricsVersion?: number;
}

interface ParseResponse {
  type: string;
  requestId: string;
  status: string;
  payload?: unknown;
}

interface WebViewHost {
  addEventListener(name: 'message', handler: (event: MessageEvent<ParseResponse>) => void): void;
  removeEventListener(name: 'message', handler: (event: MessageEvent<ParseResponse>) => void): void;
  postMessageWithAdditionalObjects(message: unknown, files: File[]): void;
}

declare global {
  interface Window {
    DesktopBridge?: DesktopBridgeApi;
    chrome?: { webview?: WebViewHost };
  }
}

const getBridge = (): DesktopBridgeApi | null => {
  if (typeof window === 'undefined') {
    return null;
  }

  return window.DesktopBridge ?? null;
};

export class DesktopUpdateRequired extends Error {
  constructor() {
    super("Finish updating InfiniteGPU Desktop to use this feature.");
  }
}

// The web bundle can reach an older desktop while its update is downloading.
// Only a known version on this specific bridge can rule out a capability.
const versionChecks = new WeakMap<DesktopBridgeApi, Promise<unknown>>();
const legacyModelBridges = new WeakMap<DesktopBridgeApi, boolean>();

function requestVersion(bridge: DesktopBridgeApi) {
  const active = versionChecks.get(bridge);
  if (active) return active;

  const request = bridge.invoke<{ version?: unknown } | null>("app:getVersion").then(reply => {
    const version = reply?.version;
    // Keep a known answer when a shell omits its version or reports 0.0.0.
    if (isVersion(version) && newerThan("0.0.0", version))
      legacyModelBridges.set(bridge, newerThan(version, modelBridgeVersion));
    else if (!legacyModelBridges.has(bridge)) legacyModelBridges.set(bridge, false);
    return reply;
  }).finally(() => versionChecks.delete(bridge));
  versionChecks.set(bridge, request);
  return request;
}

const modelBridgeVersion = "1.2.12.0";
const modelCommands = new Set([
  "runtime:prepareTraining", "runtime:prepareHubTraining", "runtime:prepareModuleTraining",
  "runtime:localModule", "runtime:importMediaGraph", "runtime:decodeText",
]);

async function requireModelSupport(bridge: DesktopBridgeApi, name: string, payload: unknown) {
  const options = payload as { capture?: boolean; listParameters?: boolean } | undefined;
  // Both methods predate capture. Older hosts silently ignore their new flags.
  if (!modelCommands.has(name) &&
      !(name === "runtime:importOnnx" && options?.capture === true) &&
      !(name === "runtime:parseOnnxModel" && options?.listParameters === true)) return;

  // A file can be selected before the startup version probe completes.
  if (!legacyModelBridges.has(bridge) || versionChecks.has(bridge)) await requestVersion(bridge);
  if (legacyModelBridges.get(bridge)) throw new DesktopUpdateRequired();
}

function measurement(value: unknown, positive = false): number | null {
  return typeof value === "number" && Number.isFinite(value) &&
    (positive ? value > 0 : value >= 0) ? value : null;
}

function hardwareName(value: unknown) {
  return typeof value === "string" && value.trim() && !/^(?:unknown|n\/a|none)$/i.test(value.trim())
    ? value.trim() : null;
}

function isoInstant(value: unknown) {
  const date = value instanceof Date ? value : typeof value === "string" ? new Date(value) : null;
  return date && Number.isFinite(date.getTime()) ? date.toISOString() : null;
}

const npuProviders = {
  windows: new Set(["OpenVINOExecutionProvider", "QNNExecutionProvider", "VitisAIExecutionProvider"]),
  android: new Set(["QNNExecutionProvider", "NnapiExecutionProvider", "SamsungNPU"]),
  ios: new Set(["CoreMLExecutionProvider"]),
};

export function normalizeHardwareMetrics(raw: HardwareMetricsRaw, platform: Platform = host): HardwareMetrics {
  const measured = raw.metricsVersion === 2;
  const calibratedAt = measured ? isoInstant(raw.calibratedAt) : null;
  // A mobile provider can also execute on the CPU or GPU. Require native placement evidence.
  const verified = platform.deviceKind === "desktop" || raw.npuVerified === true;
  const npuProvider = calibratedAt && verified && typeof raw.npuProvider === "string" &&
    npuProviders[platform.operatingSystem].has(raw.npuProvider)
    ? raw.npuProvider : null;
  const npuName = npuProvider ? hardwareName(raw.npuName) : null;
  const cores = measurement(raw.cpuCores, true);
  const memory = measurement(raw.memoryTotalGb, true);
  const videoBudget = measurement(raw.videoMemoryBudgetGb, true);
  const storage = measurement(raw.storageTotalGb, true);
  const available = (free: unknown, total: number | null) => {
    const value = measurement(free);
    return value !== null && total !== null && value > total ? null : value;
  };

  return {
    measured,
    timestamp: isoInstant(raw.timestamp),
    calibratedAt,
    cpuCores: Number.isSafeInteger(cores) ? cores : null,
    cpuFrequencyGhz: measured ? measurement(raw.cpuFrequencyGhz, true) : null,
    cpuGflops: measured ? measurement(raw.cpuGflops, true) : null,
    gpuGflops: measured ? measurement(raw.gpuGflops, true) : null,
    npuName,
    npuProvider: npuName ? npuProvider : null,
    npuGflops: npuName ? measurement(raw.npuGflops, true) : null,
    videoMemoryAvailable: measured ? available(raw.videoMemoryAvailable, videoBudget) : null,
    videoMemoryBudgetGb: measured ? videoBudget : null,
    gpuName: hardwareName(raw.gpuName),
    gpuVendor: hardwareName(raw.gpuVendor),
    memoryTotalGb: memory,
    memoryAvailableGb: available(raw.memoryAvailableGb, memory),
    // Earlier hosts reported network adapter link speed and ping to an unrelated address.
    networkDownlinkMbps: measured ? measurement(raw.networkDownlinkMbps) : null,
    networkUplinkMbps: measured ? measurement(raw.networkUplinkMbps) : null,
    networkLatencyMs: measured ? measurement(raw.networkLatencyMs) : null,
    storageFreeGb: available(raw.storageFreeGb, storage),
    storageTotalGb: storage,
  };
}

export function normalizeSharingStatus(state: SharingReply): SharingStatus {
  const capacity = state?.capacity;
  if (!capacity || (state.suspensionReason != null && (!Object.hasOwn(suspensionNotices, state.suspensionReason) ||
      !state.enabled || state.connected)) || typeof state.signedIn !== "boolean" || typeof state.enabled !== "boolean" ||
      typeof state.connected !== "boolean" || typeof state.direct !== "boolean" ||
      typeof state.configured !== "boolean" || typeof state.accelerators !== "boolean" ||
      (capacity.ready !== undefined && typeof capacity.ready !== "boolean") ||
      !Number.isSafeInteger(state.generation) || !Number.isFinite(state.minimumGrossHourly) ||
      ![state.ramGiB, state.cacheGiB, state.threads, capacity.ramGiB, capacity.cacheGiB, capacity.threads]
        .every(value => Number.isSafeInteger(value) && value >= 0) || capacity.threads < 1 ||
      !Number.isSafeInteger(state.completedLastHour) || state.completedLastHour < 0 ||
      (state.enabled && !state.signedIn) || (state.connected && !state.enabled))
    throw new Error("Could not read sharing settings from this device.");

  // Desktop 1.2.2 omits the internal SharingCapacity.Ready property from JSON.
  // Match its GiB thresholds and keep an explicit refusal from the desktop.
  const ready = capacity.ramGiB >= 1 && capacity.cacheGiB >= 1 && capacity.ready !== false;
  return { ...state, capacity: { ...capacity, ready } };
}

export const DesktopBridge = {
  async sharing(change?: SharingChange): Promise<SharingStatus> {
    const bridge = getBridge();
    if (!bridge) throw new Error("Open the InfiniteGPU app to share this device.");
    const state = change === undefined
      ? await bridge.invoke<SharingReply>("provider:getSharing")
      : await bridge.invoke<SharingReply>("provider:setSharing", {
        ...change, preferences: change.preferences ? { ...change.preferences, consentVersion: 2 } : undefined,
      });
    return normalizeSharingStatus(state);
  },

  isAvailable(): boolean {
    return getBridge() !== null;
  },

  async invoke<T = unknown>(methodName: string, payload?: unknown, signal?: AbortSignal): Promise<T> {
    signal?.throwIfAborted();
    const bridge = getBridge();
    if (!bridge) {
      throw new Error(`Desktop bridge is not available. Unable to invoke "${methodName}".`);
    }

    if ((!host.localPython && (methodName === "runtime:localModule" || methodName === "runtime:prepareModuleTraining")) ||
        (!host.desktopUpdates && methodName.startsWith("updates:"))) {
      throw new Error("This action requires the Windows app.");
    }
    if (methodName === "app:getVersion") return await requestVersion(bridge) as T;
    if (!host.mobile && methodName.startsWith("runtime:")) await requireModelSupport(bridge, methodName, payload);
    // Cancel can reach the host before a pending version check lets it register the import.
    signal?.throwIfAborted();
    return bridge.invoke<T>(methodName, payload);
  },

  emit(eventName: string, payload?: unknown): void {
    const bridge = getBridge();
    if (!bridge) {
      return;
    }

    bridge.emit(eventName, payload);
  },

  on<T = unknown>(eventName: string, handler: DesktopBridgeHandler<T>): () => void {
    const bridge = getBridge();
    if (!bridge) {
      return () => {};
    }

    const wrapped: DesktopBridgeHandler = (payload) => {
      handler(payload as T);
    };

    bridge.on(eventName, wrapped);
    return () => {
      bridge.off(eventName, wrapped);
    };
  },

  off<T = unknown>(eventName: string, handler: DesktopBridgeHandler<T>): void {
    const bridge = getBridge();
    if (!bridge) {
      return;
    }

    bridge.off(eventName, handler);
  },

  async getHardwareMetrics(): Promise<HardwareMetrics> {
    const raw = await DesktopBridge.invoke<HardwareMetricsRaw>('hardware:getMetrics');
    return normalizeHardwareMetrics(raw ?? {});
  },

  async getDeviceIdentifier(): Promise<string | null> {
    try {
      const response = await DesktopBridge.invoke<{ identifier?: string | null }>('device:getIdentifier');
      const identifier = response?.identifier;
      return typeof identifier === 'string' && identifier.trim().length > 0 ? identifier.trim() : null;
    } catch {
      return null;
    }
  },

  async getAssemblyVersion(): Promise<string | null> {
    try {
      const response = await DesktopBridge.invoke<{ version?: string | null }>('app:getVersion');
      const version = response?.version;
      return typeof version === 'string' && version.trim().length > 0 ? version.trim() : null;
    } catch {
      return null;
    }
  },

  async parseOnnxModel(file: File, signal?: AbortSignal, listParameters = false, training = false): Promise<OnnxModelParseResult> {
    const result = await withModelFile(file, 'runtime:parseOnnxModel', { listParameters, ...(training && { training }) }, signal);
    if (!isSignature(result)) throw new Error('Could not read the ONNX signature.');
    return result;
  },

  async importMediaGraph<T>(file: File, request: { taskId: string }, signal: AbortSignal): Promise<T> {
    return await withModelFile(file, 'runtime:importMediaGraph', request, signal, request.taskId) as T;
  },

  async prepareTraining(file: File, request: TrainingImport, signal: AbortSignal): Promise<PreparedTraining> {
    const result = await withModelFile(file, 'runtime:prepareTraining', request, signal, request.taskId);
    return verifyTraining(result, request);
  }
};

function isSignature(value: unknown): value is OnnxModelParseResult {
  const ports = value as Partial<OnnxModelParseResult> | null;
  return Array.isArray(ports?.inputs) && Array.isArray(ports?.outputs) &&
    (ports.kernelProfile === undefined || isKernelProfile(ports.kernelProfile)) &&
    ports.inputs.length <= 252 && ports.outputs.length <= 1024 &&
    ports.inputs.every(port => typeof port?.name === 'string' &&
      (port.encodedImage === undefined || inspectedImage(port, ports.kernelProfile)) &&
      (port.shared === undefined || typeof port.shared === 'boolean')) &&
    ports.outputs.every(port => typeof port?.name === 'string' && port.encodedImage === undefined) &&
    (ports.parameters === undefined || (Array.isArray(ports.parameters) && ports.parameters.length <= 4096 &&
      ports.parameters.every(value => typeof value === "string" && value.length <= 4096)));
}

async function withModelFile(file: File, name: string, options: object, signal?: AbortSignal, taskId?: string): Promise<unknown> {
    signal?.throwIfAborted();
    const bridge = getBridge();
    if (bridge) await requireModelSupport(bridge, name, options);
    signal?.throwIfAborted();
    const view = window.chrome?.webview;
    if (!view || !bridge) {
      throw new Error('Desktop bridge is not available. Unable to parse ONNX model.');
    }

    // Use postMessageWithAdditionalObjects to send the File object
    return new Promise((resolve, reject) => {
      const requestId = crypto.randomUUID();
      const message = {
        type: 'method',
        name,
        requestId,
        payload: { fileName: file.name, size: file.size, ...options }
      };

      const cleanup = () => {
        window.clearTimeout(timeout);
        signal?.removeEventListener('abort', cancel);
        view.removeEventListener('message', handleResponse);
      };
      const cancel = () => {
        cleanup();
        if (taskId) DesktopBridge.emit("runtime:cancelImport", { taskId });
        reject(signal?.reason ?? new DOMException('Canceled', 'AbortError'));
      };
      const handleResponse = (event: MessageEvent<ParseResponse>) => {
        const data = event.data;
        if (data?.type !== 'methodResponse' || data.requestId !== requestId) return;
        cleanup();
        const response = data.payload as { code?: string; error?: unknown } | undefined;
        if (response?.code === "unsupported_onnx_port") {
          reject(new UnsupportedOnnxPortError());
          return;
        }
        const error = response?.error;
        if (data.status === 'success' && (!error || name === 'runtime:importMediaGraph')) resolve(data.payload);
        else if (name === 'runtime:importMediaGraph')
          reject(new Error("Couldn’t open the file. Check your desktop version or supply tensors directly."));
        else reject(new Error(typeof error === "string" ? error : taskId
          ? "Unable to prepare training. Check your desktop version and try again."
          : "Could not read the ONNX signature."));
      };

      const timeout = window.setTimeout(() => {
        cleanup();
        if (taskId) DesktopBridge.emit("runtime:cancelImport", { taskId });
        reject(new Error('The desktop did not finish preparing the model in time.'));
      }, taskId ? 600000 : 120000);
      signal?.addEventListener('abort', cancel, { once: true });
      view.addEventListener('message', handleResponse);
      try {
        view.postMessageWithAdditionalObjects(message, [file]);
      } catch (reason) {
        cleanup();
        reject(reason);
      }
    });
}

export type { DesktopBridgeHandler };
