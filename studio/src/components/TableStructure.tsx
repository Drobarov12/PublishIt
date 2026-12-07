import { useEffect, useState } from "react";
import { ActionIcon, Alert, Badge, Button, Checkbox, Group, Paper, Select, Stack, Switch, Table, Text, TextInput, Title } from "@mantine/core";
import { useQueryClient } from "@tanstack/react-query";
import { notifications } from "@mantine/notifications";
import { modals } from "@mantine/modals";
import { useNavigate } from "react-router";
import { IconPencil, IconPlus, IconTrash } from "@tabler/icons-react";
import { api, errorMessage, meta } from "../api";
import type { ColumnInfo, TableInfo } from "../types";
import { ColumnModal } from "./TableForms";

export function TableStructure({ table }: { table: TableInfo }) {
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const [columnModal, setColumnModal] = useState<{ column: ColumnInfo | null } | null>(null);
  const path = meta(`tables/${encodeURIComponent(table.schema)}/${encodeURIComponent(table.name)}`);
  const isTable = table.kind === "table";

  const patch = async (body: Record<string, unknown>, message: string) => {
    try {
      const updated = await api.patch<TableInfo>(path, body);
      await queryClient.invalidateQueries({ queryKey: ["tables", table.schema] });
      notifications.show({ message, color: "teal" });
      return updated;
    } catch (e) {
      notifications.show({ message: errorMessage(e), color: "red" });
      return null;
    }
  };

  const dropColumn = (c: ColumnInfo) => modals.openConfirmModal({
    title: `Drop column ${c.name}?`,
    children: <Text size="sm">All values in this column are deleted. This cannot be undone.</Text>,
    labels: { confirm: "Drop column", cancel: "Cancel" },
    confirmProps: { color: "red" },
    onConfirm: async () => {
      try {
        await api.del(`${path}/columns/${encodeURIComponent(c.name)}`);
        await queryClient.invalidateQueries({ queryKey: ["tables", table.schema] });
      } catch (e) {
        notifications.show({ message: errorMessage(e), color: "red" });
      }
    },
  });

  const dropTable = () => {
    let cascade = false;
    modals.openConfirmModal({
      title: `Delete table ${table.name}?`,
      children: (
        <Stack gap="xs">
          <Text size="sm">The table and all its rows are deleted. This cannot be undone.</Text>
          <Checkbox label="Also drop objects that depend on it (CASCADE)" onChange={(e) => { cascade = e.currentTarget.checked; }} />
        </Stack>
      ),
      labels: { confirm: "Delete table", cancel: "Cancel" },
      confirmProps: { color: "red" },
      onConfirm: async () => {
        try {
          await api.del(`${path}${cascade ? "?cascade=true" : ""}`);
          await queryClient.invalidateQueries({ queryKey: ["tables", table.schema] });
          navigate(`/tables/${encodeURIComponent(table.schema)}`);
        } catch (e) {
          notifications.show({ message: errorMessage(e), color: "red" });
        }
      },
    });
  };

  return (
    <Stack>
      <Group justify="space-between">
        <Title order={5}>Columns</Title>
        {isTable && <Button size="xs" leftSection={<IconPlus size={14} />} onClick={() => setColumnModal({ column: null })}>Add column</Button>}
      </Group>
      <Table withTableBorder>
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Name</Table.Th><Table.Th>Type</Table.Th><Table.Th>Default</Table.Th><Table.Th>Constraints</Table.Th><Table.Th />
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {table.columns.map((c) => {
            const fk = table.foreign_keys.find((f) => f.columns.length === 1 && f.columns[0] === c.name);
            return (
              <Table.Tr key={c.name}>
                <Table.Td className="mono">{c.name}</Table.Td>
                <Table.Td className="mono">{c.type}</Table.Td>
                <Table.Td className="mono">{c.identity ? `identity (${c.identity})` : c.default ?? ""}</Table.Td>
                <Table.Td>
                  <Group gap={4}>
                    {c.is_primary_key && <Badge size="xs">PK</Badge>}
                    {!c.nullable && !c.is_primary_key && <Badge size="xs" color="gray">NOT NULL</Badge>}
                    {c.is_unique && !c.is_primary_key && <Badge size="xs" color="grape">UNIQUE</Badge>}
                    {fk && <Badge size="xs" color="blue">→ {fk.ref_schema}.{fk.ref_table}({fk.ref_columns.join(", ")})</Badge>}
                  </Group>
                </Table.Td>
                <Table.Td>
                  {isTable && (
                    <Group gap={4} justify="flex-end" wrap="nowrap">
                      <ActionIcon variant="subtle" aria-label="Edit column" onClick={() => setColumnModal({ column: c })}><IconPencil size={14} /></ActionIcon>
                      <ActionIcon variant="subtle" color="red" aria-label="Drop column" onClick={() => dropColumn(c)}><IconTrash size={14} /></ActionIcon>
                    </Group>
                  )}
                </Table.Td>
              </Table.Tr>
            );
          })}
        </Table.Tbody>
      </Table>

      {isTable && <TableSettings table={table} onPatch={patch} onDrop={dropTable} />}

      {columnModal && (
        <ColumnModal table={table} column={columnModal.column} opened onClose={() => setColumnModal(null)} />
      )}
    </Stack>
  );
}

function TableSettings({ table, onPatch, onDrop }: {
  table: TableInfo;
  onPatch: (body: Record<string, unknown>, message: string) => Promise<TableInfo | null>;
  onDrop: () => void;
}) {
  const navigate = useNavigate();
  const [name, setName] = useState(table.name);
  const [comment, setComment] = useState(table.comment ?? "");
  useEffect(() => { setName(table.name); setComment(table.comment ?? ""); }, [table.name, table.comment]);

  return (
    <Paper withBorder p="md">
      <Stack>
        <Title order={5}>Table settings</Title>
        <Group align="flex-end">
          <TextInput label="Name" value={name} onChange={(e) => setName(e.currentTarget.value)} />
          <Button variant="default" disabled={name === table.name || !name} onClick={async () => {
            const t = await onPatch({ name }, "Table renamed");
            if (t) navigate(`/tables/${encodeURIComponent(t.schema)}/${encodeURIComponent(t.name)}`);
          }}>Rename</Button>
        </Group>
        <Group align="flex-end">
          <TextInput label="Description" value={comment} onChange={(e) => setComment(e.currentTarget.value)} style={{ flex: 1 }} />
          <Button variant="default" disabled={comment === (table.comment ?? "")} onClick={() => onPatch({ comment: comment || null }, "Description saved")}>Save</Button>
        </Group>
        <Switch label="Row Level Security" description={`${table.policy_count} ${table.policy_count === 1 ? "policy" : "policies"}. With RLS on and no policy, only service_role can access the table.`}
          checked={table.rls_enabled} onChange={(e) => onPatch({ rls_enabled: e.currentTarget.checked }, "RLS updated")} />
        {!table.rls_enabled && <Alert color="red" variant="light">RLS is off: every role with a GRANT on this table can read and change every row.</Alert>}
        <Switch label="Realtime (Postgres Changes)" description="Adds the table to the publishit_realtime publication."
          checked={table.realtime} onChange={(e) => onPatch({ realtime: e.currentTarget.checked }, "Realtime updated")} />
        <Select label="Replica identity" description="'full' sends old values on UPDATE in realtime events."
          data={["default", "full"]} value={table.replica_identity === "full" ? "full" : "default"} w={240} allowDeselect={false}
          onChange={(v) => v && onPatch({ replica_identity: v }, "Replica identity updated")} />
        <Group>
          <Button color="red" variant="light" leftSection={<IconTrash size={14} />} onClick={onDrop}>Delete table</Button>
        </Group>
      </Stack>
    </Paper>
  );
}
