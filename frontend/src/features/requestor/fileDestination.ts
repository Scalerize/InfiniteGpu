type SaveWindow = Window & {
  showSaveFilePicker?: (options: { suggestedName: string }) => Promise<FileSystemFileHandle>;
};

/** Call from the click handler before any network request to retain user activation. */
export async function fileDestination(suggestedName: string) {
  try {
    return await (window as SaveWindow).showSaveFilePicker?.({ suggestedName });
  } catch (reason) {
    if (reason instanceof DOMException && ["NotAllowedError", "SecurityError", "NotSupportedError"].includes(reason.name))
      return undefined;
    throw reason;
  }
}
