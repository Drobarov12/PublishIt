import { useEffect, useState } from "react";
import { ActionIcon, Alert, Autocomplete, Button, Checkbox, Group, Modal, Stack, Switch, Table, TextInput } from "@mantine/core";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { notifications } from "@mantine/notifications";
import { IconPlus, IconTrash } from "@tabler/icons-react";
import { api, errorMessage, meta } from "../api";
import type { ColumnInfo, EnumInfo, TableInfo } from "../types";
import { COMMON_TYPES } from "../util";

/** Type picker: common types plus the enums in the database. Free text is allowed (e.g. numeric(10,2)). */
export function useTypeOptions(): string[] {
  const types = useQuery({ queryKey: ["types"], queryFn: () => api.get<{ enums: EnumInfo[] }>(meta("types")) });
  const enums = (types.data?.enums ?? []).map((e) => (e.schema === "public" ? e.name : `${e.schema}.${e.name}`));
  return [...COMMON_TYPES, ...enums];
}

interface NewColumn {
  name: string;
  type: string;
  nullable: boolean;
  default: string;
  primary_key: boolean;
  unique: boolean;
  identity: boolean;
  references: string;
}

const blankColumn = (): NewColumn => ({
  name: "", type: "text", nullable: true, default: "", primary_key: false, unique: false, identity: false, references: "",
});

const starterColumns = (): NewColumn[] => [
  { ...blankColumn(), name: "id", type: "int8", nullable: false, primary_key: true, identity: true },
  { ...blankColumn(), name: "created_at", type: "timestamptz", nullable: false, default: "now()" },
];

function columnBody(c: NewColumn) {
  return {
    name: c.name,
    type: c.type,
    nullable: c.nullable,
    default: c.default || undefined,
    primary_key: c.primary_key || undefined,
    unique: c.unique || undefined,
    identity: c.identity ? "by default" : undefined,
    references: c.references || undefined,
  };
}

export function CreateTableModal({ opened, schema, onClose, onCreated }: {
  opened: boolean; schema: string; onClose: () => void; onCreated: (t: TableInfo) => void;
}) {
  const queryClient = useQueryClient();
  const types = useTypeOptions();
  const [name, setName] = useState("");
  const [comment, setComment] = useState("");
  const [rls, setRls] = useState(true);
  const [realtime, setRealtime] = useState(false);
  const [columns, setColumns] = useState<NewColumn[]>(starterColumns);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (opened) { setName(""); setComment(""); setRls(true); setRealtime(false); setColumns(starterColumns()); setError(null); }
  }, [opened]);

  const update = (i: number, patch: Partial<NewColumn>) => setColumns((cs) => cs.map((c, j) => (j === i ? { ...c, ...patch } : c)));

  const create = async () => {
    setBusy(true);
    setError(null);
    try {
      const table = await api.post<TableInfo>(meta("tables"), {
        schema, name, comment: comment || undefined, rls_enabled: rls, realtime,
        columns: columns.filter((c) => c.name).map(columnBody),
      });
      await queryClient.invalidateQueries({ queryKey: ["tables", schema] });
      notifications.show({ message: `Table ${table.name} created`, color: "teal" });
      onClose();
      onCreated(table);
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal opened={opened} onClose={onClose} title={`New table in ${schema}`} size="xl">
      <Stack>
        {error && <Alert color="red">{error}</Alert>}
        <Group grow>
          <TextInput label="Name" value={name} onChange={(e) => setName(e.currentTarget.value)} required data-autofocus />
          <TextInput label="Description" value={comment} onChange={(e) => setComment(e.currentTarget.value)} />
        </Group>
        <Group>
          <Switch label="Row Level Security (recommended)" checked={rls} onChange={(e) => setRls(e.currentTarget.checked)} />
          <Switch label="Realtime" checked={realtime} onChange={(e) => setRealtime(e.currentTarget.checked)} />
        </Group>
        {!rls && <Alert color="red" variant="light">Without RLS, anyone with the anon key can read and change this table once it is granted.</Alert>}

        <Table>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Name</Table.Th><Table.Th>Type</Table.Th><Table.Th>Default</Table.Th><Table.Th>References</Table.Th>
              <Table.Th>PK</Table.Th><Table.Th>Identity</Table.Th><Table.Th>Nullable</Table.Th><Table.Th>Unique</Table.Th><Table.Th />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {columns.map((c, i) => (
              <Table.Tr key={i}>
                <Table.Td><TextInput size="xs" value={c.name} onChange={(e) => update(i, { name: e.currentTarget.value })} /></Table.Td>
                <Table.Td><Autocomplete size="xs" data={types} value={c.type} onChange={(v) => update(i, { type: v })} /></Table.Td>
                <Table.Td><TextInput size="xs" placeholder="e.g. now()" value={c.default} disabled={c.identity} onChange={(e) => update(i, { default: e.currentTarget.value })} /></Table.Td>
                <Table.Td><TextInput size="xs" placeholder="table(id)" value={c.references} onChange={(e) => update(i, { references: e.currentTarget.value })} /></Table.Td>
                <Table.Td><Checkbox checked={c.primary_key} onChange={(e) => update(i, { primary_key: e.currentTarget.checked })} /></Table.Td>
                <Table.Td><Checkbox checked={c.identity} onChange={(e) => update(i, { identity: e.currentTarget.checked })} /></Table.Td>
                <Table.Td><Checkbox checked={c.nullable} onChange={(e) => update(i, { nullable: e.currentTarget.checked })} /></Table.Td>
                <Table.Td><Checkbox checked={c.unique} onChange={(e) => update(i, { unique: e.currentTarget.checked })} /></Table.Td>
                <Table.Td>
                  <ActionIcon variant="subtle" color="red" aria-label="Remove column" onClick={() => setColumns((cs) => cs.filter((_, j) => j !== i))}>
                    <IconTrash size={14} />
                  </ActionIcon>
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
        <Button variant="subtle" leftSection={<IconPlus size={14} />} onClick={() => setColumns((cs) => [...cs, blankColumn()])} w="fit-content">
          Add column
        </Button>
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>Cancel</Button>
          <Button onClick={create} loading={busy} disabled={!name}>Create table</Button>
        </Group>
      </Stack>
    </Modal>
  );
}

/** Add a column (column = null) or edit one. */
export function ColumnModal({ table, column, opened, onClose }: {
  table: TableInfo; column: ColumnInfo | null; opened: boolean; onClose: () => void;
}) {
  const queryClient = useQueryClient();
  const types = useTypeOptions();
  const [c, setC] = useState<NewColumn>(blankColumn);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (!opened) return;
    setError(null);
    setC(column
      ? { ...blankColumn(), name: column.name, type: column.type, nullable: column.nullable, default: column.default ?? "" }
      : blankColumn());
  }, [opened, column]);

  const base = meta(`tables/${encodeURIComponent(table.schema)}/${encodeURIComponent(table.name)}/columns`);

  const save = async () => {
    setBusy(true);
    setError(null);
    try {
      if (column) {
        const body: Record<string, unknown> = {};
        if (c.name !== column.name) body.name = c.name;
        if (c.type !== column.type) body.type = c.type;
        if (c.nullable !== column.nullable) body.nullable = c.nullable;
        if (c.default !== (column.default ?? "")) body.default = c.default || null;
        if (Object.keys(body).length > 0) await api.patch(`${base}/${encodeURIComponent(column.name)}`, body);
      } else {
        await api.post(base, columnBody(c));
      }
      await queryClient.invalidateQueries({ queryKey: ["tables", table.schema] });
      await queryClient.invalidateQueries({ queryKey: ["rows", table.schema, table.name] });
      onClose();
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal opened={opened} onClose={onClose} title={column ? `Edit column ${column.name}` : "Add column"}>
      <Stack>
        {error && <Alert color="red">{error}</Alert>}
        <TextInput label="Name" value={c.name} onChange={(e) => setC({ ...c, name: e.currentTarget.value })} required data-autofocus />
        <Autocomplete label="Type" data={types} value={c.type} onChange={(v) => setC({ ...c, type: v })}
          description={column ? "Existing values are converted with a cast" : undefined} />
        <TextInput label="Default" placeholder="SQL expression, e.g. now() or 'draft'" value={c.default}
          onChange={(e) => setC({ ...c, default: e.currentTarget.value })} />
        {!column && (
          <TextInput label="References" placeholder="table(id) or schema.table(id)" value={c.references}
            onChange={(e) => setC({ ...c, references: e.currentTarget.value })} />
        )}
        <Checkbox label="Nullable" checked={c.nullable} onChange={(e) => setC({ ...c, nullable: e.currentTarget.checked })} />
        {!column && <Checkbox label="Unique" checked={c.unique} onChange={(e) => setC({ ...c, unique: e.currentTarget.checked })} />}
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>Cancel</Button>
          <Button onClick={save} loading={busy} disabled={!c.name || !c.type}>Save</Button>
        </Group>
      </Stack>
    </Modal>
  );
}
