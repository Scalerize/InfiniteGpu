import { DialogShell } from "../../shared/components/DialogShell";
import { inputStyle, primaryButton, secondaryButton } from "../requestor/components/request/formStyles";

export function NameDialog({ value, close, save }: { value: string; close: () => void; save: (name: string) => void }) {
  return (
    <DialogShell
      open
      managedFocus
      title="Rename"
      onDismiss={close}
      closeLabel="Close rename dialog"
      containerClassName="md:!max-w-sm"
      contentWrapperClassName="!p-5 !space-y-4"
    >
      <form
        onSubmit={(event) => {
          event.preventDefault();
          const name = String(new FormData(event.currentTarget).get("name")).trim();
          if (name) {
            save(name);
            close();
          }
        }}
      >
        <input aria-label="Name" name="name" className={inputStyle} defaultValue={value} maxLength={128} required />
        <div className="mt-4 flex justify-end gap-2">
          <button type="button" className={secondaryButton} onClick={close}>
            Cancel
          </button>
          <button className={primaryButton}>Save</button>
        </div>
      </form>
    </DialogShell>
  );
}
