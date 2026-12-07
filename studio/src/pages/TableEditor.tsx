import { useState } from "react";
import { Badge, Button, Group, NavLink, ScrollArea, Select, Stack, Tabs, Text, TextInput, Title, Tooltip, Alert, Loader } from "@mantine/core";
import { useQuery } from "@tanstack/react-query";
import { useNavigate, useParams } from "react-router";
import { IconPlus, IconSearch, IconShieldOff, IconBolt } from "@tabler/icons-react";
import { api, meta } from "../api";
import type { SchemaInfo, TableInfo } from "../types";
import { TableData } from "../components/TableData";
import { TableStructure } from "../components/TableStructure";
import { CreateTableModal } from "../components/TableForms";

export function TableEditor() {
  const { schema = "public", table } = useParams();
  const navigate = useNavigate();
  const [filter, setFilter] = useState("");
  const [creating, setCreating] = useState(false);

  const schemas = useQuery({ queryKey: ["schemas"], queryFn: () => api.get<SchemaInfo[]>(meta("schemas")) });
  const tables = useQuery({
    queryKey: ["tables", schema],
    queryFn: () => api.get<TableInfo[]>(meta(`tables?schema=${encodeURIComponent(schema)}`)),
  });

  const current = tables.data?.find((t) => t.name === table);
  const visible = (tables.data ?? []).filter((t) => t.name.toLowerCase().includes(filter.toLowerCase()));
  const isSystem = schemas.data?.find((s) => s.name === schema)?.system ?? false;

  return (
    <Group align="flex-start" wrap="nowrap" gap="md" h="calc(100vh - 84px)">
      <Stack w={240} miw={240} gap="xs" h="100%">
        <Select
          label="Schema"
          data={(schemas.data ?? []).map((s) => ({ value: s.name, label: s.system ? `${s.name} (system)` : s.name }))}
          value={schema}
          onChange={(v) => v && navigate(`/tables/${encodeURIComponent(v)}`)}
          allowDeselect={false}
          searchable
        />
        <TextInput placeholder="Search tables" leftSection={<IconSearch size={14} />} value={filter} onChange={(e) => setFilter(e.currentTarget.value)} />
        <Button leftSection={<IconPlus size={16} />} variant="light" onClick={() => setCreating(true)}>New table</Button>
        <ScrollArea style={{ flex: 1 }}>
          {tables.isLoading && <Loader size="sm" />}
          {visible.map((t) => (
            <NavLink
              key={t.id}
              label={t.name}
              active={t.name === table}
              onClick={() => navigate(`/tables/${encodeURIComponent(schema)}/${encodeURIComponent(t.name)}`)}
              rightSection={
                <Group gap={4} wrap="nowrap">
                  {t.kind !== "table" && <Badge size="xs" variant="light" color="gray">{t.kind === "view" ? "view" : "mv"}</Badge>}
                  {t.kind === "table" && !t.rls_enabled && (
                    <Tooltip label="RLS is off: anyone with the anon key can read and write this table (if granted)">
                      <IconShieldOff size={14} color="var(--mantine-color-red-6)" />
                    </Tooltip>
                  )}
                  {t.realtime && <Tooltip label="Realtime on"><IconBolt size={14} color="var(--mantine-color-yellow-6)" /></Tooltip>}
                </Group>
              }
            />
          ))}
          {tables.data?.length === 0 && <Text size="sm" c="dimmed" p="xs">No tables in {schema}.</Text>}
        </ScrollArea>
      </Stack>

      <Stack style={{ flex: 1, minWidth: 0 }} h="100%">
        {!table && <Text c="dimmed">Pick a table, or create one.</Text>}
        {table && tables.isSuccess && !current && <Alert color="yellow">Table {schema}.{table} not found.</Alert>}
        {current && (
          <>
            <Group justify="space-between">
              <Group gap="xs">
                <Title order={3}>{current.name}</Title>
                {current.kind === "table" && (
                  <Badge color={current.rls_enabled ? "teal" : "red"} variant="light">RLS {current.rls_enabled ? "on" : "off"}</Badge>
                )}
                {current.realtime && <Badge color="yellow" variant="light">Realtime</Badge>}
                <Text size="sm" c="dimmed">~{current.row_estimate.toLocaleString()} rows</Text>
              </Group>
            </Group>
            {isSystem && (
              <Alert color="blue" variant="light">
                <Text size="sm">{schema} is managed by PublishIt. Change it with care: the Auth and Storage modules depend on it.</Text>
              </Alert>
            )}
            <Tabs defaultValue="data" keepMounted={false} style={{ flex: 1, display: "flex", flexDirection: "column", minHeight: 0 }}>
              <Tabs.List>
                <Tabs.Tab value="data">Data</Tabs.Tab>
                <Tabs.Tab value="structure">Structure</Tabs.Tab>
              </Tabs.List>
              <Tabs.Panel value="data" pt="sm" style={{ flex: 1, minHeight: 0 }}>
                <TableData table={current} />
              </Tabs.Panel>
              <Tabs.Panel value="structure" pt="sm">
                <TableStructure table={current} />
              </Tabs.Panel>
            </Tabs>
          </>
        )}
      </Stack>

      <CreateTableModal opened={creating} schema={schema} onClose={() => setCreating(false)}
        onCreated={(t) => navigate(`/tables/${encodeURIComponent(t.schema)}/${encodeURIComponent(t.name)}`)} />
    </Group>
  );
}
