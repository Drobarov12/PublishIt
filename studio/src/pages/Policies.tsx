import { useEffect, useState } from "react";
import { Alert, Badge, Button, Card, Code, Group, Modal, MultiSelect, Select, SimpleGrid, Stack, Switch, Text, Textarea, TextInput, Title, ActionIcon } from "@mantine/core";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { notifications } from "@mantine/notifications";
import { modals } from "@mantine/modals";
import { IconPencil, IconPlus, IconTrash } from "@tabler/icons-react";
import { api, errorMessage, meta } from "../api";
import type { PolicyInfo, SchemaInfo, TableInfo } from "../types";
import { POLICY_TEMPLATES } from "../util";

const COMMANDS = ["ALL", "SELECT", "INSERT", "UPDATE", "DELETE"] as const;
const ROLES = ["anon", "authenticated", "service_role", "public"];

export function Policies() {
  const queryClient = useQueryClient();
  const [schema, setSchema] = useState("public");
  const [editing, setEditing] = useState<{ table: TableInfo; policy: PolicyInfo | null } | null>(null);

  const schemas = useQuery({ queryKey: ["schemas"], queryFn: () => api.get<SchemaInfo[]>(meta("schemas")) });
  const tables = useQuery({ queryKey: ["tables", schema], queryFn: () => api.get<TableInfo[]>(meta(`tables?schema=${encodeURIComponent(schema)}`)) });
  const policies = useQuery({ queryKey: ["policies", schema], queryFn: () => api.get<PolicyInfo[]>(meta(`policies?schema=${encodeURIComponent(schema)}`)) });

  const refresh = () => {
    queryClient.invalidateQueries({ queryKey: ["policies", schema] });
    queryClient.invalidateQueries({ queryKey: ["tables", schema] });
  };

  const remove = (p: PolicyInfo) => modals.openConfirmModal({
    title: `Delete policy "${p.name}"?`,
    labels: { confirm: "Delete", cancel: "Cancel" },
    confirmProps: { color: "red" },
    onConfirm: async () => {
      try {
        await api.del(meta(`policies/${encodeURIComponent(p.schema)}/${encodeURIComponent(p.table)}/${encodeURIComponent(p.name)}`));
        refresh();
      } catch (e) {
        notifications.show({ message: errorMessage(e), color: "red" });
      }
    },
  });

  const enableRls = async (t: TableInfo) => {
    try {
      await api.patch(meta(`tables/${encodeURIComponent(t.schema)}/${encodeURIComponent(t.name)}`), { rls_enabled: true });
      refresh();
    } catch (e) {
      notifications.show({ message: errorMessage(e), color: "red" });
    }
  };

  return (
    <Stack>
      <Group justify="space-between">
        <Title order={3}>Row Level Security policies</Title>
        <Select data={(schemas.data ?? []).map((s) => s.name)} value={schema} onChange={(v) => v && setSchema(v)} allowDeselect={false} w={200} />
      </Group>
      <Text size="sm" c="dimmed">
        Policies decide which rows each role can read and change. With RLS on and no policy, a table is closed to everyone except service_role.
      </Text>
      {(tables.data ?? []).filter((t) => t.kind === "table").map((t) => {
        const tablePolicies = (policies.data ?? []).filter((p) => p.table === t.name);
        return (
          <Card key={t.id} withBorder>
            <Group justify="space-between" mb="xs">
              <Group gap="xs">
                <Title order={5}>{t.name}</Title>
                <Badge color={t.rls_enabled ? "teal" : "red"} variant="light">RLS {t.rls_enabled ? "on" : "off"}</Badge>
              </Group>
              <Group gap="xs">
                {!t.rls_enabled && <Button size="xs" color="red" variant="light" onClick={() => enableRls(t)}>Enable RLS</Button>}
                <Button size="xs" leftSection={<IconPlus size={14} />} onClick={() => setEditing({ table: t, policy: null })}>New policy</Button>
              </Group>
            </Group>
            {tablePolicies.length === 0 && <Text size="sm" c="dimmed">No policies.</Text>}
            <SimpleGrid cols={{ base: 1, lg: 2 }}>
              {tablePolicies.map((p) => (
                <Card key={p.name} withBorder padding="sm">
                  <Group justify="space-between" wrap="nowrap">
                    <Group gap="xs">
                      <Text fw={600} size="sm">{p.name}</Text>
                      <Badge size="xs">{p.command}</Badge>
                      {!p.permissive && <Badge size="xs" color="orange">restrictive</Badge>}
                    </Group>
                    <Group gap={4} wrap="nowrap">
                      <ActionIcon variant="subtle" aria-label="Edit policy" onClick={() => setEditing({ table: t, policy: p })}><IconPencil size={14} /></ActionIcon>
                      <ActionIcon variant="subtle" color="red" aria-label="Delete policy" onClick={() => remove(p)}><IconTrash size={14} /></ActionIcon>
                    </Group>
                  </Group>
                  <Text size="xs" c="dimmed">to {p.roles.join(", ")}</Text>
                  {p.using && <Text size="xs">USING <Code>{p.using}</Code></Text>}
                  {p.check && <Text size="xs">WITH CHECK <Code>{p.check}</Code></Text>}
                </Card>
              ))}
            </SimpleGrid>
          </Card>
        );
      })}
      {editing && <PolicyModal table={editing.table} policy={editing.policy} onClose={() => setEditing(null)} onSaved={refresh} />}
    </Stack>
  );
}

function PolicyModal({ table, policy, onClose, onSaved }: { table: TableInfo; policy: PolicyInfo | null; onClose: () => void; onSaved: () => void }) {
  const [name, setName] = useState(policy?.name ?? "");
  const [command, setCommand] = useState<string>(policy?.command ?? "SELECT");
  const [roles, setRoles] = useState<string[]>(policy?.roles ?? ["authenticated"]);
  const [usingExpr, setUsing] = useState(policy?.using ?? "");
  const [check, setCheck] = useState(policy?.check ?? "");
  const [permissive, setPermissive] = useState(policy?.permissive ?? true);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  // Guess the owner column for templates.
  const ownerColumn = table.columns.find((c) => ["user_id", "owner", "owner_id", "author_id", "created_by"].includes(c.name) && c.type === "uuid")?.name ?? "user_id";
  const hasUsing = command !== "INSERT";
  const hasCheck = command !== "SELECT" && command !== "DELETE";

  useEffect(() => { if (!hasUsing) setUsing(""); if (!hasCheck) setCheck(""); }, [hasUsing, hasCheck]);

  const applyTemplate = (label: string | null) => {
    const t = POLICY_TEMPLATES.find((x) => x.label === label);
    if (!t) return;
    setName(t.label);
    setCommand(t.command);
    setRoles(t.roles);
    setUsing(t.using?.replace("{col}", ownerColumn) ?? "");
    setCheck(t.check?.replace("{col}", ownerColumn) ?? "");
  };

  const save = async () => {
    setBusy(true);
    setError(null);
    try {
      if (policy) {
        await api.patch(meta(`policies/${encodeURIComponent(table.schema)}/${encodeURIComponent(table.name)}/${encodeURIComponent(policy.name)}`), {
          name, roles, using: hasUsing && usingExpr ? usingExpr : undefined, check: hasCheck && check ? check : undefined,
        });
      } else {
        await api.post(meta("policies"), {
          schema: table.schema, table: table.name, name, command, permissive, roles,
          using: hasUsing && usingExpr ? usingExpr : undefined, check: hasCheck && check ? check : undefined,
        });
      }
      onSaved();
      onClose();
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal opened onClose={onClose} title={policy ? `Edit policy on ${table.name}` : `New policy on ${table.name}`} size="lg">
      <Stack>
        {error && <Alert color="red">{error}</Alert>}
        {!policy && (
          <Select label="Start from a template" placeholder="Pick a template" data={POLICY_TEMPLATES.map((t) => t.label)} onChange={applyTemplate} clearable />
        )}
        <TextInput label="Name" value={name} onChange={(e) => setName(e.currentTarget.value)} required />
        <Group grow>
          <Select label="Command" data={[...COMMANDS]} value={command} onChange={(v) => v && setCommand(v)} disabled={!!policy}
            description={policy ? "Delete and recreate to change the command" : undefined} allowDeselect={false} />
          <MultiSelect label="Roles" data={ROLES} value={roles} onChange={setRoles} />
        </Group>
        {!policy && <Switch label="Permissive (policies are OR-ed). Restrictive policies must all pass." checked={permissive} onChange={(e) => setPermissive(e.currentTarget.checked)} />}
        {hasUsing && (
          <Textarea label="USING" description="Which existing rows the role can see / change. Example: user_id = auth.uid()"
            className="mono" autosize minRows={2} value={usingExpr} onChange={(e) => setUsing(e.currentTarget.value)} />
        )}
        {hasCheck && (
          <Textarea label="WITH CHECK" description="Which new or changed rows are allowed."
            className="mono" autosize minRows={2} value={check} onChange={(e) => setCheck(e.currentTarget.value)} />
        )}
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>Cancel</Button>
          <Button onClick={save} loading={busy} disabled={!name}>Save policy</Button>
        </Group>
      </Stack>
    </Modal>
  );
}
