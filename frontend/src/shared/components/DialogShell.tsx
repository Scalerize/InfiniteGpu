import { type ReactNode, useRef } from "react";
import * as Dialog from "@radix-ui/react-dialog";
import { X } from "lucide-react";

interface DialogShellProps {
  open: boolean;
  onDismiss: () => void;
  closeLabel: string;
  /** Opt in when the dialog contains no third-party portal that manages focus. */
  managedFocus?: boolean;
  /** Keep a compact title and the close button outside long scrolling content. */
  pinnedTitle?: boolean;
  footer?: ReactNode;
  dismissDisabled?: boolean;
  children: ReactNode;
  title?: ReactNode;
  badgeIcon?: ReactNode;
  badgeLabel?: ReactNode;
  helperText?: ReactNode;
  helperId?: string;
  overlayClassName?: string;
  containerClassName?: string;
  closeButtonClassName?: string;
  contentWrapperClassName?: string;
  closeIcon?: ReactNode;
}

const baseOverlayClassName =
  "ig-dialog-frame fixed inset-0 z-50 bg-slate-950/60 md:px-4 backdrop-blur dark:bg-slate-950/80";
const baseContainerClassName =
  "ig-dialog relative w-full max-w-3xl overflow-hidden rounded-2xl border border-slate-200 bg-white text-slate-800 shadow-xl dark:border-slate-700 dark:bg-slate-900 dark:text-slate-100";
const baseCloseButtonClassName =
  "absolute z-20 right-4 top-4 rounded-full border border-slate-200 bg-white p-2 text-slate-500 transition hover:bg-slate-50 hover:text-slate-700 dark:border-slate-700 dark:bg-slate-900 dark:text-slate-400 dark:hover:bg-slate-800 dark:hover:text-slate-200";
const baseContentWrapperClassName = "space-y-8 p-8";

const mergeClassNames = (base: string, extra?: string) =>
  extra ? `${base} ${extra}` : base;

export const DialogShell = ({
  open,
  onDismiss,
  closeLabel,
  children,
  title,
  badgeIcon,
  badgeLabel,
  helperText,
  helperId,
  overlayClassName,
  containerClassName,
  closeButtonClassName,
  contentWrapperClassName,
  closeIcon,
  managedFocus = false,
  pinnedTitle = false,
  footer,
  dismissDisabled = false,
}: DialogShellProps) => {
  const Title = managedFocus ? Dialog.Title : "h2";
  const opener = useRef<HTMLElement | null>(null);
  if (!open) {
    return null;
  }

  const shouldRenderHeader = Boolean((!pinnedTitle && (badgeIcon || badgeLabel || title)) || helperText);

  const content = (
    <>
        <button
          type="button"
          className={mergeClassNames(baseCloseButtonClassName, closeButtonClassName)}
          onClick={onDismiss}
          disabled={dismissDisabled}
          aria-label={closeLabel}
        >
          {closeIcon ?? <X className="h-4 w-4" />}
        </button>
        {pinnedTitle && (
          <header className="flex min-h-[4.125rem] shrink-0 items-center gap-3 border-b border-slate-200 py-3 pl-4 pr-16 sm:pl-8 dark:border-slate-700">
            {(badgeIcon || badgeLabel) && (
              <span className="inline-flex shrink-0 items-center gap-2 rounded-full bg-indigo-50 p-2 text-xs font-semibold text-indigo-700 sm:px-3 sm:py-1 dark:bg-indigo-950 dark:text-indigo-300">
                {badgeIcon}
                <span className={badgeIcon ? "max-sm:sr-only" : undefined}>{badgeLabel}</span>
              </span>
            )}
            <Title className="line-clamp-2 min-w-0 text-lg font-semibold leading-5 text-slate-900 [overflow-wrap:anywhere] dark:text-white">
              {title}
            </Title>
          </header>
        )}
        <div className="max-h-[calc(var(--dialog-height)-2px)] overflow-y-auto overscroll-contain max-md:h-full max-md:max-h-full">
          <div
            className={mergeClassNames(
              baseContentWrapperClassName,
              contentWrapperClassName
            )}
          >
            {shouldRenderHeader && (
              <header className="flex flex-col gap-2">
                {!pinnedTitle && (badgeIcon || badgeLabel) && (
                  <span className="inline-flex items-center gap-2 self-start rounded-full border border-indigo-100 bg-indigo-50 px-3 py-1 text-xs font-semibold uppercase tracking-wide text-indigo-600 dark:border-indigo-900/50 dark:bg-indigo-950/50 dark:text-indigo-400">
                    {badgeIcon}
                    {badgeLabel}
                  </span>
                )}
                {!pinnedTitle && title && (
                  <Title className="pr-10 text-2xl font-semibold text-slate-900 [overflow-wrap:anywhere] dark:text-white">{title}</Title>
                )}
                {helperText && (
                  <p id={helperId} className="text-sm text-slate-500 dark:text-slate-400">
                    {helperText}
                  </p>
                )}
              </header>
            )}
            {children}
          </div>
        </div>
        {footer}
    </>
  );

  const overlay = mergeClassNames(baseOverlayClassName, overlayClassName);
  const container = mergeClassNames(baseContainerClassName, containerClassName) + (pinnedTitle || footer ? " flex flex-col" : "");
  if (!managedFocus) {
    return <div className={overlay}><div className={container}>{content}</div></div>;
  }

  return (
    <Dialog.Root open={open} onOpenChange={next => { if (!next && !dismissDisabled) onDismiss(); }}>
      <Dialog.Portal>
        <Dialog.Overlay className={overlay}>
          <Dialog.Content
            className={container}
            aria-describedby={helperId}
            onOpenAutoFocus={() => {
              opener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
            }}
            onCloseAutoFocus={event => {
              if (opener.current?.isConnected) {
                event.preventDefault();
                opener.current.focus({ preventScroll: true });
              }
            }}
            onInteractOutside={event => event.preventDefault()}
          >
            {content}
          </Dialog.Content>
        </Dialog.Overlay>
      </Dialog.Portal>
    </Dialog.Root>
  );
};
