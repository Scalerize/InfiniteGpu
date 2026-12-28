import { host } from "../host";
import { NavLink } from "react-router-dom";
import * as DropdownMenu from "@radix-ui/react-dropdown-menu";
import {
  LayoutDashboard,
  Cpu,
  Braces,
  Settings,
  Send,
  Wallet,
  ChevronsUpDown,
  ChevronDown,
  LogOut,
  UserRoundPen,
  Palette,
  Check,
  MessageSquare,
  MessagesSquare,
} from "lucide-react";
import { localPreview } from "../utils/apiClient";
import scalerize from "../../assets/logo-blue.png";
import { useThemeStore, type ThemeMode } from "../stores/themeStore";

const menuItem = "flex cursor-pointer items-center gap-2 rounded-lg px-3 py-2 outline-none transition data-[highlighted]:bg-indigo-50 data-[highlighted]:text-indigo-700 dark:data-[highlighted]:bg-indigo-950/50 dark:data-[highlighted]:text-indigo-300";

type NavItem = {
  to: string;
  label: string;
  Icon: typeof LayoutDashboard;
};

const NAV_GROUPS: { title?: string; items: NavItem[] }[] = [
  { items: [{ to: "/", label: "Dashboard", Icon: LayoutDashboard }] },
  {
    title: "Run models",
    items: [
      { to: "/requests", label: "Requests", Icon: Send },
      { to: "/studio", label: "Studio", Icon: MessagesSquare },
      { to: "/api-access", label: "API access", Icon: Braces },
    ],
  },
  {
    title: "Share your device",
    items: [{ to: "/tasks", label: "Provider tasks", Icon: Cpu }],
  },
  { items: [{ to: "/finance", label: "Payments & earnings", Icon: Wallet }] },
];

export type AppNavigationProps = {
  mobileNavOpen: boolean;
  onCloseMobileNav: () => void;
  userPresentation: {
    initials: string;
    label: string;
    badge: string;
  };
  onRequestProfileUpdate: () => void;
  onSignOut: () => void;
};

export const AppNavigation = ({
  mobileNavOpen,
  onCloseMobileNav,
  userPresentation,
  onRequestProfileUpdate,
  onSignOut,
}: AppNavigationProps) => {
  const { mode, setMode } = useThemeStore();

  const themeOptions: { value: ThemeMode; label: string }[] = [
    { value: 'light', label: 'Light' },
    { value: 'dark', label: 'Dark' },
    { value: 'system', label: 'System' },
  ];

  return (
  <nav
    id="app-navigation"
    aria-label="Main"
    className={`min-h-0 flex-1 flex-col bg-white md:flex md:w-64 md:flex-none md:border-r md:border-slate-200 dark:bg-slate-900 dark:md:border-slate-800 ${
      mobileNavOpen ? "flex" : "hidden"
    }`}
  >
      <div className="hidden shrink-0 items-center gap-3 px-5 pb-2 pt-5 md:flex">
        <img src={scalerize} alt="" className="size-10 shrink-0 rounded-xl dark:bg-white" />
        <div>
          <h1 className="text-xl font-semibold leading-6 tracking-tight text-slate-900 dark:text-white">
            InfiniteGPU
          </h1>
          <p className="text-xs leading-5 text-slate-500 dark:text-slate-400">
            {localPreview ? "Local mode" : "Distributed compute"}
          </p>
        </div>
      </div>

      <div className="min-h-0 flex-1 space-y-4 overflow-y-auto px-3 py-3 md:space-y-6">
        {NAV_GROUPS.map(({ title, items }) => (
          <div key={items[0].to} className="last:border-t last:border-slate-200 last:pt-3 dark:last:border-slate-800">
            {title && (
              <h2 className="mb-1 px-3 text-xs font-medium text-slate-500 dark:text-slate-400">
                {host.mobile && items[0].to === "/tasks" ? "My devices" : title}
              </h2>
            )}
            <ul className="space-y-1">
              {items.map(({ to, label, Icon }) => (
                <li key={to}>
                  <NavLink
                    to={to}
                    end={to === "/"}
                    onClick={onCloseMobileNav}
                    className={({ isActive }) =>
                      `relative flex min-h-11 items-center gap-3 rounded-lg px-3 py-2 text-sm focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-blue-500 motion-safe:transition-colors ${
                        isActive
                          ? "bg-blue-50 font-semibold text-blue-800 before:absolute before:left-0 before:h-5 before:w-1 before:rounded-full before:bg-blue-600 dark:bg-blue-500/15 dark:text-white dark:before:bg-blue-400 dark:[&>svg]:text-blue-300"
                          : "font-medium text-slate-600 hover:bg-slate-100 hover:text-slate-900 dark:text-slate-300 dark:hover:bg-slate-800 dark:hover:text-white [&>svg]:text-slate-500 dark:[&>svg]:text-slate-400"
                      }`
                    }
                  >
                    <Icon aria-hidden className="size-5 shrink-0" strokeWidth={1.75} />
                    {label}
                  </NavLink>
                </li>
              ))}
            </ul>
          </div>
        ))}
      </div>

      <div className="shrink-0 border-t border-slate-200 p-3 dark:border-slate-800">
        <DropdownMenu.Root>
          <DropdownMenu.Trigger asChild>
            <button
              type="button"
              className="flex w-full items-center gap-3 rounded-lg px-2 py-2 text-left text-slate-600 transition hover:bg-slate-100 focus:outline-none focus:ring-2 focus:ring-indigo-200 focus:ring-offset-2 dark:text-slate-300 dark:hover:bg-slate-800 dark:focus:ring-indigo-800"
            >
              <span className="flex size-9 shrink-0 items-center justify-center rounded-full bg-blue-50 text-sm font-semibold text-blue-800 dark:bg-blue-500/15 dark:text-blue-200">
                {userPresentation.initials}
              </span>
              <div className="flex min-w-0 flex-1 flex-col">
                <span className="truncate text-sm font-semibold text-slate-800 dark:text-slate-200">
                  {userPresentation.label}
                </span>
                <span className="text-xs text-slate-500 dark:text-slate-400">
                  {userPresentation.badge}
                </span>
              </div>
              <ChevronsUpDown aria-hidden className="size-4 text-slate-500 dark:text-slate-400" />
            </button>
          </DropdownMenu.Trigger>
          <DropdownMenu.Portal>
            <DropdownMenu.Content
              className="ig-profile-menu z-50 max-h-[var(--radix-dropdown-menu-content-available-height)] min-w-[220px] overflow-x-hidden overflow-y-auto rounded-xl border border-slate-200 bg-white p-1.5 text-sm text-slate-700 shadow-xl will-change-[transform,opacity] dark:border-slate-700 dark:bg-slate-800 dark:text-slate-200"
              sideOffset={8}
              align="end"
              collisionPadding={8}
            >
              <DropdownMenu.Label className="px-3 py-2 text-xs font-semibold text-slate-600 dark:text-slate-400">
                Profile
              </DropdownMenu.Label>
              <DropdownMenu.Item
                onSelect={() => {
                  onRequestProfileUpdate();
                }}
                className={menuItem}
              >
                <UserRoundPen className="h-4 w-4" />
                Update profile
              </DropdownMenu.Item>

              <DropdownMenu.Separator className="my-1 h-px bg-slate-100 dark:bg-slate-700" />

              <DropdownMenu.Label className="px-3 py-2 text-xs font-semibold text-slate-600 dark:text-slate-400">
                Appearance
              </DropdownMenu.Label>

              <DropdownMenu.Sub>
                <DropdownMenu.SubTrigger className={`${menuItem} data-[state=open]:bg-indigo-50 data-[state=open]:text-indigo-700 dark:data-[state=open]:bg-indigo-950/50 dark:data-[state=open]:text-indigo-300`}>
                  <Palette className="h-4 w-4" />
                  <span className="flex-1">Theme</span>
                  <ChevronDown className="h-3 w-3 -rotate-90" />
                </DropdownMenu.SubTrigger>
                <DropdownMenu.Portal>
                  <DropdownMenu.SubContent
                    className="z-50 min-w-[160px] rounded-xl border border-slate-200 bg-white p-1.5 text-sm text-slate-700 shadow-xl will-change-[transform,opacity] dark:border-slate-700 dark:bg-slate-800 dark:text-slate-200"
                    sideOffset={8}
                    alignOffset={-5}
                  >
                    {themeOptions.map((option) => (
                      <DropdownMenu.Item
                        key={option.value}
                        onSelect={() => {
                          setMode(option.value);
                        }}
                        className={menuItem}
                      >
                        <span className="flex h-4 w-4 items-center justify-center">
                          {mode === option.value && <Check className="h-4 w-4" />}
                        </span>
                        {option.label}
                      </DropdownMenu.Item>
                    ))}
                  </DropdownMenu.SubContent>
                </DropdownMenu.Portal>
              </DropdownMenu.Sub>

              <DropdownMenu.Separator className="my-1 h-px bg-slate-100 dark:bg-slate-700" />

              <DropdownMenu.Item
                onSelect={() => {
                  window.open("https://github.com/Scalerize/InfiniteGpu/issues", "_blank");
                }}
                className={menuItem}
              >
                <MessageSquare className="h-4 w-4" />
                Send feedback
              </DropdownMenu.Item>

              <DropdownMenu.Item asChild className={menuItem}>
                <NavLink to="/settings" onClick={onCloseMobileNav}
                  className="aria-[current=page]:bg-indigo-50 aria-[current=page]:text-indigo-700 dark:aria-[current=page]:bg-indigo-950 dark:aria-[current=page]:text-indigo-300">
                  <Settings size={16} aria-hidden /> Settings
                </NavLink>
              </DropdownMenu.Item>
              <DropdownMenu.Separator className="my-1 h-px bg-slate-100 dark:bg-slate-700" />

              <DropdownMenu.Item
                onSelect={() => {
                  onSignOut();
                }}
                className="flex cursor-pointer items-center gap-2 rounded-lg px-3 py-2 font-semibold text-rose-700 dark:text-rose-300 outline-none transition hover:bg-rose-50 data-[highlighted]:bg-rose-50 dark:hover:bg-rose-950/30 dark:data-[highlighted]:bg-rose-950/30"
              >
                <LogOut className="h-4 w-4" />
                Disconnect
              </DropdownMenu.Item>
            </DropdownMenu.Content>
          </DropdownMenu.Portal>
        </DropdownMenu.Root>
      </div>
  </nav>
  );
};
