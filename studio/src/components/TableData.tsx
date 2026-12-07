import { useEffect, useState } from "react";
import { ActionIcon, Alert, Button, Checkbox, Drawer, Group, Pagination, ScrollArea, Select, Stack, Table, Text, Textarea, Tooltip } from "@mantine/core";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { notifications } from "@mantine/notifications";
import { modals } from "@mantine/modals";
import { IconArrowDown, IconArrowUp, IconPlus, IconRefresh } from "@tabler/icons-react";
import { errorMessage } from "../api";
import { runSql, toObjects } from "../sql";
import type { ColumnInfo, TableInfo } from "../types";
import { deleteRowSql, insertRowSql, selectPageSql, updateRowSql, type CellValue } from "../util";

const PAGE_SIZE = 50;
type TextRow = Record<string, string | null>;

export function TableData({ table }: { table: TableInfo }) {
  const queryClient = useQueryClient();
  const [page, setPage] = useState(1);
  const [sort, setSort] = useState<{ column: string; desc: boolean } | null>(
    table.primary_key[0] ? { column: table.primary_key[0], desc: false } : null,
  );
  const [editing, setEditing] = useState<TextRow | "new" | null>(null);

  useEffect(() => {
    setPage(1);
    setSort(table.primary_key[0] ? { column: table.primary_key[0], desc: false } : null);
  }, [table.schema, table.name, table.primary_key]);

  const key = ["rows", table.schema, table.name, page, sort];
  const rows = useQuery({
    queryKey: key,
    queryFn: async () => {
      const result = await runSql(selectPageSql(table.schema, table.name, {
        orderBy: sort?.column, desc: sort?.desc, limit: PAGE_SIZE, offset: (page - 1) * PAGE_SIZE,
      }));
      return { total: Number(result.result_sets[0].rows[0][0]), rows: toObjects(result, 1) };
    },
  });

  const editable = table.kind === "table" && table.primary_key.length > 0;
  const total = rows.data?.total ?? 0;
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["rows", table.schema, table.name] });

  return (
    <Stack h="100%" gap="xs">
      <Group justify="space-between">
        <Group gap="xs">
          <Button size="xs" leftSection={<IconPlus size={14} />} disabled={table.kind !== "table"} onClick={() => setEditing("new")}>
            Insert row
          </Button>
          <Tooltip label="Refresh">
            <ActionIcon variant="subtle" onClick={refresh} aria-label="Refresh"><IconRefresh size={16} /></ActionIcon>
          </Tooltip>
          {!editable && table.kind === "table" && <Text size="xs" c="dimmed">No primary key: rows can be added but not edited here.</Text>}
        </Group>
        <Group gap="xs">
          <Text size="sm" c="dimmed">{total.toLocaleString()} rows</Text>
          <Pagination size="sm" total={Math.max(1, Math.ceil(total / PAGE_SIZE))} value={page} onChange={setPage} />
        </Group>
      </Group>

      {rows.error && <Alert color="red">{errorMessage(rows.error)}</Alert>}
      <ScrollArea style={{ flex: 1 }}>
        <Table striped highlightOnHover withTableBorder withColumnBorders stickyHeader className="mono">
          <Table.Thead>
            <Table.Tr>
              {table.columns.map((c) => (
                <Table.Th key={c.name} style={{ cursor: "pointer", whiteSpace: "nowrap" }}
                  onClick={() => setSort((s) => (s?.column === c.name ? { column: c.name, desc: !s.desc } : { column: c.name, desc: false }))}>
                  <Group gap={4} wrap="nowrap">
                    <span>{c.name}</span>
                    <Text span size="xs" c="dimmed">{c.type}</Text>
                    {sort?.column === c.name && (sort.desc ? <IconArrowDown size={12} /> : <IconArrowUp size={12} />)}
                  </Group>
                </Table.Th>
              ))}
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.data?.rows.map((row, i) => (
              <Table.Tr key={i} className={editable ? "clickable-row" : undefined} onClick={() => editable && setEditing(row)}>
                {table.columns.map((c) => (
                  <Table.Td key={c.name} className="cell">
                    {row[c.name] === null ? <span className="null">NULL</span> : row[c.name]}
                  </Table.Td>
                ))}
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </ScrollArea>

      <RowEditor table={table} row={editing} onClose={() => setEditing(null)} onSaved={() => { setEditing(null); refresh(); }} />
    </Stack>
  );
}

interface FieldState {
  value: string;
  isNull: boolean;
  touched: boolean;
}

/** Insert or edit one row. Values are text and cast to the column type by Postgres. */
function RowEditor({ table, row, onClose, onSaved }: { table: TableInfo; row: TextRow | "new" | null; onClose: () => void; onSaved: () => void }) {
  const isNew = row === "new";
  const [fields, setFields] = useState<Record<string, FieldState>>({});
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (row === null) return;
    setError(null);
    setFields(Object.fromEntries(table.columns.map((c) => {
      const v = isNew ? null : row[c.name];
      return [c.name, { value: v ?? "", isNull: !isNew && v === null, touched: false }];
    })));
  }, [row, table.columns, isNew]);

  const writable = (c: ColumnInfo) => !c.generated && c.identity !== "always";

  const save = async () => {
    setBusy(true);
    setError(null);
    try {
      const changed: CellValue[] = table.columns
        .filter((c) => writable(c) && fields[c.name]?.touched)
        .map((c) => ({ column: c.name, type: c.type, value: fields[c.name].isNull ? null : fields[c.name].value }));
      if (isNew) {
        await runSql(insertRowSql(table.schema, table.name, changed));
      } else {
        if (changed.length === 0) { onClose(); return; }
        await runSql(updateRowSql(table.schema, table.name, changed, keyOf(table, row as TextRow)));
      }
      notifications.show({ message: isNew ? "Row inserted" : "Row updated", color: "teal" });
      onSaved();
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const remove = () => modals.openConfirmModal({
    title: "Delete row?",
    children: <Text size="sm">This cannot be undone.</Text>,
    labels: { confirm: "Delete", cancel: "Cancel" },
    confirmProps: { color: "red" },
    onConfirm: async () => {
      try {
        await runSql(deleteRowSql(table.schema, table.name, keyOf(table, row as TextRow)));
        notifications.show({ message: "Row deleted", color: "teal" });
        onSaved();
      } catch (e) {
        notifications.show({ message: errorMessage(e), color: "red" });
      }
    },
  });

  const set = (name: string, patch: Partial<FieldState>) =>
    setFields((f) => ({ ...f, [name]: { ...f[name], ...patch, touched: true } }));

  return (
    <Drawer opened={row !== null} onClose={onClose} position="right" size="lg" title={isNew ? "Insert row" : "Edit row"}>
      <Stack>
        {error && <Alert color="red">{error}</Alert>}
        {isNew && <Text size="xs" c="dimmed">Fields you leave untouched get the column default.</Text>}
        {table.columns.map((c) => {
          const f = fields[c.name];
          if (!f) return null;
          const label = (
            <Group gap={6}>
              <span>{c.name}</span>
              <Text span size="xs" c="dimmed">{c.type}</Text>
              {c.is_primary_key && <Text span size="xs" c="teal">PK</Text>}
            </Group>
          );
          const description = !writable(c) ? "Generated by the database" : c.default ? `Default: ${c.default}` : undefined;
          const disabled = !writable(c) || f.isNull;
          return (
            <Stack key={c.name} gap={2}>
              {c.enum_values || c.type === "boolean" ? (
                <Select label={label} description={description} disabled={disabled}
                  data={c.enum_values ?? ["true", "false"]} value={f.isNull ? null : f.value || null}
                  onChange={(v) => set(c.name, { value: v ?? "" })} />
              ) : (
                <Textarea label={label} description={description} disabled={disabled} autosize minRows={1} maxRows={8}
                  className="mono" value={f.value} onChange={(e) => set(c.name, { value: e.currentTarget.value })} />
              )}
              {c.nullable && writable(c) && (
                <Checkbox size="xs" label="NULL" checked={f.isNull} onChange={(e) => set(c.name, { isNull: e.currentTarget.checked })} />
              )}
            </Stack>
          );
        })}
        <Group justify="space-between">
          {!isNew ? <Button color="red" variant="light" onClick={remove}>Delete row</Button> : <span />}
          <Group>
            <Button variant="default" onClick={onClose}>Cancel</Button>
            <Button onClick={save} loading={busy}>Save</Button>
          </Group>
        </Group>
      </Stack>
    </Drawer>
  );
}

function keyOf(table: TableInfo, row: TextRow): CellValue[] {
  return table.primary_key.map((k) => ({
    column: k,
    type: table.columns.find((c) => c.name === k)!.type,
    value: row[k],
  }));
}
