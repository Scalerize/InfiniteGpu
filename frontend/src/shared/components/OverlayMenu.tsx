import * as Menu from "@radix-ui/react-dropdown-menu";
import type { ComponentProps, ReactElement, ReactNode } from "react";

export function OverlayMenu({ trigger, children }: { trigger: ReactElement; children: ReactNode }) {
  return (
    <Menu.Root>
      <Menu.Trigger asChild>{trigger}</Menu.Trigger>
      <Menu.Portal>
        <Menu.Content
          align="start"
          sideOffset={8}
          collisionPadding={{ top: 48, right: 16, bottom: 16, left: 16 }}
          className="z-50 max-h-[var(--radix-dropdown-menu-content-available-height)] w-80 max-w-[var(--radix-dropdown-menu-content-available-width)] overflow-auto rounded-xl border border-slate-200 bg-white p-1.5 text-slate-900 shadow-xl dark:border-slate-700 dark:bg-slate-900 dark:text-slate-100"
        >
          {children}
        </Menu.Content>
      </Menu.Portal>
    </Menu.Root>
  );
}

export function OverlayMenuItem({ className = "", ...props }: ComponentProps<typeof Menu.Item>) {
  return (
    <Menu.Item
      {...props}
      className={"flex min-w-0 cursor-pointer items-center gap-2.5 rounded-lg px-2.5 py-2 text-sm outline-none data-[highlighted]:bg-slate-100 dark:data-[highlighted]:bg-slate-800 " + className}
    />
  );
}
