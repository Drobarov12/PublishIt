import { useState } from "react";
import { Alert, Badge, Button, Checkbox, Code, Drawer, Group, Menu, ActionIcon, Modal, Pagination, PasswordInput, Stack, Table, Text, TextInput, Title } from "@mantine/core";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { notifications } from "@mantine/notifications";
import { modals } from "@mantine/modals";
import { IconDots, IconPlus, IconSearch } from "@tabler/icons-react";
import { api, errorMessage, proxy } from "../api";
import type { AuthUser } from "../types";

const PER_PAGE = 50;

export function AuthUsers() {
  const queryClient = useQueryClient();
  const [page, setPage] = useState(1);
  const [search, setSearch] = useState("");
  const [creating, setCreating] = useState(false);
  const [viewing, setViewing] = useState<AuthUser | null>(null);

  const users = useQuery({
    queryKey: ["users", page],
    queryFn: () => api.get<{ users: AuthUser[]; total: number }>(proxy.auth(`admin/users?page=${page}&per_page=${PER_PAGE}`)),
  });
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["users"] });
  const visible = (users.data?.users ?? []).filter((u) => (u.email ?? "").toLowerCase().includes(search.toLowerCase()));

  const update = async (u: AuthUser, body: Record<string, unknown>, message: string) => {
    try {
      await api.put(proxy.auth(`admin/users/${u.id}`), body);
      notifications.show({ message, color: "teal" });
      refresh();
    } catch (e) {
      notifications.show({ message: errorMessage(e), color: "red" });
    }
  };

  const remove = (u: AuthUser) => modals.openConfirmModal({
    title: `Delete ${u.email}?`,
    children: <Text size="sm">The user and their sessions are deleted. Rows they own in your tables stay.</Text>,
    labels: { confirm: "Delete user", cancel: "Cancel" },
    confirmProps: { color: "red" },
    onConfirm: async () => {
      try {
        await api.del(proxy.auth(`admin/users/${u.id}`));
        refresh();
      } catch (e) {
        notifications.show({ message: errorMessage(e), color: "red" });
      }
    },
  });

  const banned = (u: AuthUser) => !!u.banned_until && new Date(u.banned_until) > new Date();

  return (
    <Stack>
      <Group justify="space-between">
        <Title order={3}>Users</Title>
        <Group>
          <TextInput placeholder="Filter this page by email" leftSection={<IconSearch size={14} />} value={search} onChange={(e) => setSearch(e.currentTarget.value)} />
          <Button leftSection={<IconPlus size={16} />} onClick={() => setCreating(true)}>Add user</Button>
        </Group>
      </Group>
      {users.error && <Alert color="red">{errorMessage(users.error)}</Alert>}
      <Table striped highlightOnHover withTableBorder>
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Email</Table.Th><Table.Th>Status</Table.Th><Table.Th>Created</Table.Th><Table.Th>Last sign in</Table.Th><Table.Th>ID</Table.Th><Table.Th />
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {visible.map((u) => (
            <Table.Tr key={u.id} className="clickable-row" onClick={() => setViewing(u)}>
              <Table.Td>{u.email}</Table.Td>
              <Table.Td>
                {banned(u) ? <Badge color="red">Banned</Badge> : u.email_confirmed_at ? <Badge color="teal">Confirmed</Badge> : <Badge color="yellow">Waiting for confirmation</Badge>}
              </Table.Td>
              <Table.Td>{new Date(u.created_at).toLocaleString()}</Table.Td>
              <Table.Td>{u.last_sign_in_at ? new Date(u.last_sign_in_at).toLocaleString() : "—"}</Table.Td>
              <Table.Td className="mono">{u.id}</Table.Td>
              <Table.Td onClick={(e) => e.stopPropagation()}>
                <Menu position="bottom-end">
                  <Menu.Target><ActionIcon variant="subtle" aria-label="User actions"><IconDots size={16} /></ActionIcon></Menu.Target>
                  <Menu.Dropdown>
                    {!u.email_confirmed_at && <Menu.Item onClick={() => update(u, { email_confirm: true }, "Email confirmed")}>Confirm email</Menu.Item>}
                    {banned(u)
                      ? <Menu.Item onClick={() => update(u, { ban_duration: "none" }, "User unbanned")}>Unban</Menu.Item>
                      : <Menu.Item onClick={() => update(u, { ban_duration: "36500d" }, "User banned and signed out")}>Ban (signs out)</Menu.Item>}
                    <Menu.Item color="red" onClick={() => remove(u)}>Delete</Menu.Item>
                  </Menu.Dropdown>
                </Menu>
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      <Group justify="space-between">
        <Text size="sm" c="dimmed">{users.data?.total ?? 0} users</Text>
        <Pagination total={Math.max(1, Math.ceil((users.data?.total ?? 0) / PER_PAGE))} value={page} onChange={setPage} />
      </Group>

      <CreateUserModal opened={creating} onClose={() => setCreating(false)} onCreated={refresh} />
      <Drawer opened={viewing !== null} onClose={() => setViewing(null)} position="right" size="lg" title={viewing?.email}>
        {viewing && (
          <Stack>
            <Text size="sm">ID: <Code>{viewing.id}</Code></Text>
            <Text size="sm">Role: {viewing.role}</Text>
            <Text size="sm">Confirmed: {viewing.email_confirmed_at ? new Date(viewing.email_confirmed_at).toLocaleString() : "no"}</Text>
            <Text size="sm">Banned until: {viewing.banned_until ? new Date(viewing.banned_until).toLocaleString() : "—"}</Text>
            <Text size="sm" fw={600}>User metadata</Text>
            <Code block>{JSON.stringify(viewing.user_metadata, null, 2)}</Code>
            <Text size="sm" fw={600}>App metadata</Text>
            <Code block>{JSON.stringify(viewing.app_metadata, null, 2)}</Code>
          </Stack>
        )}
      </Drawer>
    </Stack>
  );
}

function CreateUserModal({ opened, onClose, onCreated }: { opened: boolean; onClose: () => void; onCreated: () => void }) {
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [confirm, setConfirm] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const create = async () => {
    setBusy(true);
    setError(null);
    try {
      await api.post(proxy.auth("admin/users"), { email, password: password || undefined, email_confirm: confirm });
      setEmail("");
      setPassword("");
      onCreated();
      onClose();
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal opened={opened} onClose={onClose} title="Add user">
      <Stack>
        {error && <Alert color="red">{error}</Alert>}
        <TextInput label="Email" type="email" value={email} onChange={(e) => setEmail(e.currentTarget.value)} required data-autofocus />
        <PasswordInput label="Password" description="Leave empty for a user who sets a password through recovery" value={password}
          onChange={(e) => setPassword(e.currentTarget.value)} autoComplete="new-password" />
        <Checkbox label="Mark the email as confirmed" checked={confirm} onChange={(e) => setConfirm(e.currentTarget.checked)} />
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>Cancel</Button>
          <Button onClick={create} loading={busy} disabled={!email}>Create user</Button>
        </Group>
      </Stack>
    </Modal>
  );
}
