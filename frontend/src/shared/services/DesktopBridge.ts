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
  dataType?: string;
  /** Unknown axes are -1. A scalar has shape [] and unknown rank has no shape. */
  shape?: number[];
}

export interface OnnxModelParseResult {
  inputs: OnnxPort[];
  outputs: OnnxPort[];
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

interface SharingReply extends SharingPreferences {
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
  timestamp?: string | Date;
  metricsVersion?: number;
}

interface ParseResponse {
  type: string;
  requestId: string;
  status: string;
  payload?: OnnxModelParseResult;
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

export function normalizeHardwareMetrics(raw: HardwareMetricsRaw): HardwareMetrics {
  const measured = raw.metricsVersion === 2;
  const calibratedAt = measured ? isoInstant(raw.calibratedAt) : null;
  const npuProviders = new Set(["OpenVINOExecutionProvider", "QNNExecutionProvider", "VitisAIExecutionProvider"]);
  const npuProvider = calibratedAt && typeof raw.npuProvider === "string" && npuProviders.has(raw.npuProvider)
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
  if (!capacity || typeof state.signedIn !== "boolean" || typeof state.enabled !== "boolean" ||
      typeof state.connected !== "boolean" || typeof state.direct !== "boolean" ||
      typeof state.configured !== "boolean" || typeof state.accelerators !== "boolean" ||
      (capacity.ready !== undefined && typeof capacity.ready !== "boolean") ||
      !Number.isSafeInteger(state.generation) || !Number.isFinite(state.minimumGrossHourly) ||
      ![state.ramGiB, state.cacheGiB, state.threads, capacity.ramGiB, capacity.cacheGiB, capacity.threads]
        .every(value => Number.isSafeInteger(value) && value >= 0) || capacity.threads < 1 ||
      !Number.isSafeInteger(state.completedLastHour) || state.completedLastHour < 0 ||
      (state.enabled && !state.signedIn) || (state.connected && !state.enabled))
    throw new Error("Could not read sharing settings from Windows.");

  // Desktop 1.2.2 omits the internal SharingCapacity.Ready property from JSON.
  // Match its GiB thresholds and keep an explicit refusal from the desktop.
  const ready = capacity.ramGiB >= 1 && capacity.cacheGiB >= 1 && capacity.ready !== false;
  return { ...state, capacity: { ...capacity, ready } };
}

export const DesktopBridge = {
  async sharing(change?: SharingChange): Promise<SharingStatus> {
    const bridge = getBridge();
    if (!bridge) throw new Error("Open the Windows app to share this PC.");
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

  async invoke<T = unknown>(methodName: string, payload?: unknown): Promise<T> {
    const bridge = getBridge();
    if (!bridge) {
      throw new Error(`Desktop bridge is not available. Unable to invoke "${methodName}".`);
    }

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

  async parseOnnxModel(file: File, signal?: AbortSignal): Promise<OnnxModelParseResult> {
    signal?.throwIfAborted();
    const view = window.chrome?.webview;
    if (!view || !getBridge()) {
      throw new Error('Desktop bridge is not available. Unable to parse ONNX model.');
    }

    // Use postMessageWithAdditionalObjects to send the File object
    return new Promise((resolve, reject) => {
      const requestId = crypto.randomUUID();
      const message = {
        type: 'method',
        name: 'runtime:parseOnnxModel',
        requestId,
        payload: { fileName: file.name, size: file.size }
      };

      const cleanup = () => {
        window.clearTimeout(timeout);
        signal?.removeEventListener('abort', cancel);
        view.removeEventListener('message', handleResponse);
      };
      const cancel = () => {
        cleanup();
        reject(signal?.reason ?? new DOMException('Canceled', 'AbortError'));
      };
      const handleResponse = (event: MessageEvent<ParseResponse>) => {
        const data = event.data;
        if (data?.type !== 'methodResponse' || data.requestId !== requestId) return;
        cleanup();
        const ports = data.payload;
        if (data.status === 'success' && Array.isArray(ports?.inputs) && Array.isArray(ports?.outputs) &&
            ports.inputs.length <= 252 && ports.outputs.length <= 1024 &&
            ports.inputs.every(port => typeof port?.name === 'string') &&
            ports.outputs.every(port => typeof port?.name === 'string')) resolve(ports);
        else reject(new Error('Could not read the ONNX signature.'));
      };

      const timeout = window.setTimeout(() => {
        cleanup();
        reject(new Error('Parse ONNX model request timed out'));
      }, 120000);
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
};

export type { DesktopBridgeHandler };
