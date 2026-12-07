import { lazy, Suspense, useEffect } from "react";
import { AppShell, Group, NavLink as MantineNavLink, Text, ActionIcon, Tooltip, Center, Loader, useMantineColorScheme, Title } from "@mantine/core";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { NavLink, Navigate, Route, Routes } from "react-router";
import {
  IconTable, IconTerminal2, IconUsers, IconShieldLock, IconFolder, IconFunction, IconSettings, IconLogout, IconSun, IconMoon,
} from "@tabler/icons-react";
import { ApiError, api, UNAUTHORIZED_EVENT } from "./api";
import { Login } from "./pages/Login";
import { TableEditor } from "./pages/TableEditor";
import { AuthUsers } from "./pages/AuthUsers";
import { Policies } from "./pages/Policies";
import { Storage } from "./pages/Storage";
import { Functions } from "./pages/Functions";
import { Settings } from "./pages/Settings";

// Monaco is large: load the SQL editor only when it is opened.
const SqlEditor = lazy(() => import("./pages/SqlEditor"));

const NAV = [
  { to: "/tables", label: "Table Editor", icon: IconTable },
  { to: "/sql", label: "SQL Editor", icon: IconTerminal2 },
  { to: "/auth", label: "Authentication", icon: IconUsers },
  { to: "/policies", label: "Policies", icon: IconShieldLock },
  { to: "/storage", label: "Storage", icon: IconFolder },
  { to: "/functions", label: "Functions", icon: IconFunction },
  { to: "/settings", label: "Settings", icon: IconSettings },
];

export function App() {
  const queryClient = useQueryClient();
  const session = useQuery({
    queryKey: ["session"],
    queryFn: () => api.get<{ username: string }>("/studio/api/session"),
    retry: false,
  });

  // Any 401 (expired cookie) brings back the login screen.
  useEffect(() => {
    const onUnauthorized = () => queryClient.setQueryData(["session"], null);
    window.addEventListener(UNAUTHORIZED_EVENT, onUnauthorized);
    return () => window.removeEventListener(UNAUTHORIZED_EVENT, onUnauthorized);
  }, [queryClient]);

  if (session.isLoading) return <Center h="100%"><Loader /></Center>;
  const loggedOut = !session.data || (session.error instanceof ApiError && session.error.status === 401);
  if (loggedOut) return <Login onLogin={() => queryClient.invalidateQueries()} />;

  return (
    <AppShell header={{ height: 52 }} navbar={{ width: 220, breakpoint: "sm" }} padding="md">
      <AppShell.Header>
        <Group h="100%" px="md" justify="space-between">
          <Title order={4}>PublishIt Studio</Title>
          <Group gap="xs">
            <Text size="sm" c="dimmed">{session.data!.username}</Text>
            <ColorSchemeToggle />
            <Tooltip label="Log out">
              <ActionIcon
                variant="subtle"
                aria-label="Log out"
                onClick={async () => {
                  await api.post("/studio/api/logout");
                  queryClient.clear();
                  queryClient.setQueryData(["session"], null);
                }}
              >
                <IconLogout size={18} />
              </ActionIcon>
            </Tooltip>
          </Group>
        </Group>
      </AppShell.Header>

      <AppShell.Navbar p="xs">
        {NAV.map(({ to, label, icon: Icon }) => (
          <NavLink key={to} to={to} style={{ textDecoration: "none", color: "inherit" }}>
            {({ isActive }) => <MantineNavLink component="span" label={label} active={isActive} leftSection={<Icon size={18} />} />}
          </NavLink>
        ))}
      </AppShell.Navbar>

      <AppShell.Main>
        <Suspense fallback={<Loader />}>
          <Routes>
            <Route path="/" element={<Navigate to="/tables" replace />} />
            <Route path="/tables/:schema?/:table?" element={<TableEditor />} />
            <Route path="/sql" element={<SqlEditor />} />
            <Route path="/auth" element={<AuthUsers />} />
            <Route path="/policies" element={<Policies />} />
            <Route path="/storage/:bucket?/*" element={<Storage />} />
            <Route path="/functions" element={<Functions />} />
            <Route path="/settings" element={<Settings />} />
            <Route path="*" element={<Navigate to="/tables" replace />} />
          </Routes>
        </Suspense>
      </AppShell.Main>
    </AppShell>
  );
}

function ColorSchemeToggle() {
  const { colorScheme, setColorScheme } = useMantineColorScheme();
  const dark = colorScheme === "dark";
  return (
    <Tooltip label={dark ? "Light mode" : "Dark mode"}>
      <ActionIcon variant="subtle" aria-label="Toggle color scheme" onClick={() => setColorScheme(dark ? "light" : "dark")}>
        {dark ? <IconSun size={18} /> : <IconMoon size={18} />}
      </ActionIcon>
    </Tooltip>
  );
}
