import * as Menu from "@radix-ui/react-dropdown-menu";
import { Link } from "react-router-dom";
import { Archive, Ellipsis, type LucideIcon } from "lucide-react";

type Action = { label: string; icon: LucideIcon } & ({ to: string } | { run: () => void });
type Props = {
  name: string;
  visible: [Action, Action];
  more: Action[];
  onArchive: () => void;
  disabled?: boolean;
};

const actionStyle =
  "inline-flex h-9 shrink-0 items-center justify-center gap-2 rounded-lg text-sm font-medium transition-colors focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 disabled:opacity-50";
const secondaryAction =
  actionStyle +
  " border border-slate-200 bg-white text-slate-700 hover:bg-slate-50 data-[state=open]:bg-slate-100 dark:border-slate-600 dark:bg-slate-900 dark:text-slate-200 dark:hover:bg-slate-800 dark:data-[state=open]:bg-slate-800";
const itemStyle =
  "flex cursor-pointer items-center gap-3 rounded-md px-3 py-2.5 text-sm outline-none data-[highlighted]:bg-slate-100 dark:data-[highlighted]:bg-slate-800";

export function RowActions({ name, visible, more, onArchive, disabled }: Props) {
  return (
    <fieldset
      aria-label={"Actions for " + name}
      className="flex min-w-0 shrink-0 items-center gap-2"
      disabled={disabled}
    >
      {visible.map((action) => {
        const Icon = action.icon;
        const label = (
          <>
            <Icon size={16} aria-hidden className="@[18rem]:block hidden" />
            {action.label}
          </>
        );
        const className = secondaryAction + " flex-1 whitespace-nowrap px-2 @[20rem]:px-3 @[35rem]:flex-none";
        return "to" in action ? (
          <Link key={action.label} className={className} to={action.to}>
            {label}
          </Link>
        ) : (
          <button type="button" key={action.label} className={className} onClick={action.run}>
            {label}
          </button>
        );
      })}
      <Menu.Root>
        <Menu.Trigger asChild>
          <button
            type="button"
            aria-label={"More actions for " + name}
            title="More actions"
            className={secondaryAction + " w-9"}
          >
            <Ellipsis size={18} />
          </button>
        </Menu.Trigger>
        <Menu.Portal>
          <Menu.Content
            align="end"
            sideOffset={6}
            collisionPadding={{ top: 48, right: 12, bottom: 12, left: 12 }}
            className="z-50 max-h-[var(--radix-dropdown-menu-content-available-height)] w-48 overflow-auto rounded-xl border border-slate-200 bg-white p-1.5 text-slate-700 shadow-xl dark:border-slate-700 dark:bg-slate-900 dark:text-slate-100"
          >
            {more.map((action) => {
              const Icon = action.icon;
              const label = (
                <>
                  <Icon size={16} aria-hidden />
                  {action.label}
                </>
              );
              return "to" in action ? (
                <Menu.Item key={action.label} className={itemStyle} asChild>
                  <Link to={action.to}>{label}</Link>
                </Menu.Item>
              ) : (
                <Menu.Item key={action.label} className={itemStyle} onSelect={action.run}>
                  {label}
                </Menu.Item>
              );
            })}
            <Menu.Separator className="my-1 h-px bg-slate-200 dark:bg-slate-700" />
            <Menu.Item className={itemStyle + " text-red-700 dark:text-red-400"} onSelect={onArchive}>
              <Archive size={16} />
              Archive
            </Menu.Item>
          </Menu.Content>
        </Menu.Portal>
      </Menu.Root>
    </fieldset>
  );
}
