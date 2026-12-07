import "../monaco";
import { useRef, useState } from "react";
import { Alert, Badge, Button, Group, Kbd, NavLink, ScrollArea, Stack, Table, Tabs, Text, TextInput, Tooltip, ActionIcon, Title } from "@mantine/core";
import { useMantineColorScheme } from "@mantine/core";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { notifications } from "@mantine/notifications";
import { modals } from "@mantine/modals";
import { Editor, type OnMount } from "@monaco-editor/react";
import { IconDeviceFloppy, IconPlayerPlay, IconPlus, IconTrash } from "@tabler/icons-react";
import { ApiError, api, errorMessage, meta } from "../api";
import { runSql } from "../sql";
import type { QueryResult, Snippet } from "../types";

export default function SqlEditor() {
  const queryClient = useQueryClient();
  const { colorScheme } = useMantineColorScheme();
  const [query, setQuery] = useState("select * from auth.users limit 10;");
  const [snippet, setSnippet] = useState<Snippet | null>(null);
  const [name, setName] = useState("Untitled");
  const [result, setResult] = useState<QueryResult | null>(null);
  const [error, setError] = useState<ApiError | Error | null>(null);
  const [running, setRunning] = useState(false);
  const editorRef = useRef<Parameters<OnMount>[0] | null>(null);
  const runRef = useRef<() => void>(() => {});

  const snippets = useQuery({ queryKey: ["snippets"], queryFn: () => api.get<Snippet[]>(meta("snippets")) });

  const run = async () => {
    // Run the selection if there is one, otherwise everything.
    const editor = editorRef.current;
    const selection = editor?.getSelection();
    const selected = selection && !selection.isEmpty() ? editor!.getModel()!.getValueInRange(selection) : null;
    setRunning(true);
    setError(null);
    try {
      setResult(await runSql(selected ?? query));
    } catch (e) {
      setResult(null);
      setError(e as Error);
    } finally {
      setRunning(false);
    }
  };
  runRef.current = run;

  const onMount: OnMount = (editor, monaco) => {
    editorRef.current = editor;
    editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.Enter, () => runRef.current());
  };

  const save = async () => {
    try {
      const saved = snippet
        ? await api.patch<Snippet>(meta(`snippets/${snippet.id}`), { name, query })
        : await api.post<Snippet>(meta("snippets"), { name, query });
      setSnippet(saved);
      await queryClient.invalidateQueries({ queryKey: ["snippets"] });
      notifications.show({ message: "Snippet saved", color: "teal" });
    } catch (e) {
      notifications.show({ message: errorMessage(e), color: "red" });
    }
  };

  const open = (s: Snippet | null) => {
    setSnippet(s);
    setName(s?.name ?? "Untitled");
    setQuery(s?.query ?? "");
    setResult(null);
    setError(null);
  };

  const remove = (s: Snippet) => modals.openConfirmModal({
    title: `Delete snippet "${s.name}"?`,
    labels: { confirm: "Delete", cancel: "Cancel" },
    confirmProps: { color: "red" },
    onConfirm: async () => {
      await api.del(meta(`snippets/${s.id}`));
      if (snippet?.id === s.id) open(null);
      await queryClient.invalidateQueries({ queryKey: ["snippets"] });
    },
  });

  return (
    <Group align="flex-start" wrap="nowrap" h="calc(100vh - 84px)">
      <Stack w={220} miw={220} h="100%" gap="xs">
        <Group justify="space-between">
          <Title order={5}>Snippets</Title>
          <Tooltip label="New query">
            <ActionIcon variant="subtle" onClick={() => open(null)} aria-label="New query"><IconPlus size={16} /></ActionIcon>
          </Tooltip>
        </Group>
        <ScrollArea style={{ flex: 1 }}>
          {snippets.data?.map((s) => (
            <NavLink key={s.id} label={s.name} active={snippet?.id === s.id} onClick={() => open(s)}
              rightSection={
                <ActionIcon size="sm" variant="subtle" color="red" aria-label="Delete snippet"
                  onClick={(e) => { e.stopPropagation(); remove(s); }}><IconTrash size={12} /></ActionIcon>
              } />
          ))}
          {snippets.data?.length === 0 && <Text size="sm" c="dimmed">Saved queries appear here.</Text>}
        </ScrollArea>
      </Stack>

      <Stack style={{ flex: 1, minWidth: 0 }} h="100%" gap="xs">
        <Group justify="space-between">
          <TextInput value={name} onChange={(e) => setName(e.currentTarget.value)} w={280} aria-label="Snippet name" />
          <Group gap="xs">
            <Text size="xs" c="dimmed"><Kbd>Ctrl</Kbd> + <Kbd>Enter</Kbd> runs the selection or everything</Text>
            <Button variant="default" leftSection={<IconDeviceFloppy size={16} />} onClick={save} disabled={!name}>Save</Button>
            <Button leftSection={<IconPlayerPlay size={16} />} onClick={run} loading={running}>Run</Button>
          </Group>
        </Group>
        <div style={{ height: "40%", minHeight: 160, border: "1px solid var(--mantine-color-default-border)" }}>
          <Editor language="pgsql" value={query} onChange={(v) => setQuery(v ?? "")} onMount={onMount}
            theme={colorScheme === "dark" ? "vs-dark" : "vs"}
            options={{ minimap: { enabled: false }, fontSize: 13, scrollBeyondLastLine: false, tabSize: 2, automaticLayout: true }} />
        </div>
        <Text size="xs" c="dimmed">Runs as the database admin (superuser): RLS does not apply. Statement timeout 60 s, at most 1000 rows shown per result.</Text>
        <ScrollArea style={{ flex: 1 }}>
          {error && (
            <Alert color="red" title={error instanceof ApiError ? `Error ${error.code}` : "Error"}>
              <Text size="sm" className="mono">{error.message}</Text>
              {error instanceof ApiError && error.details && <Text size="sm" className="mono">{error.details}</Text>}
              {error instanceof ApiError && error.hint && <Text size="sm">Hint: {error.hint}</Text>}
            </Alert>
          )}
          {result && <Results result={result} />}
        </ScrollArea>
      </Stack>
    </Group>
  );
}

function Results({ result }: { result: QueryResult }) {
  const summary = (
    <Group gap="xs">
      <Text size="sm" c="dimmed">{result.duration_ms} ms</Text>
      {result.rows_affected >= 0 && <Badge variant="light">{result.rows_affected} rows affected</Badge>}
    </Group>
  );
  if (result.result_sets.length === 0) return <Stack>{summary}<Text size="sm">Success. No rows returned.</Text></Stack>;

  return (
    <Stack gap="xs">
      {summary}
      <Tabs defaultValue={String(result.result_sets.length - 1)} keepMounted={false}>
        {result.result_sets.length > 1 && (
          <Tabs.List>
            {result.result_sets.map((_, i) => <Tabs.Tab key={i} value={String(i)}>Result {i + 1}</Tabs.Tab>)}
          </Tabs.List>
        )}
        {result.result_sets.map((set, i) => (
          <Tabs.Panel key={i} value={String(i)} pt="xs">
            <Text size="xs" c="dimmed" mb={4}>
              {set.row_count} {set.row_count === 1 ? "row" : "rows"}{set.truncated ? ` (first ${set.rows.length} shown)` : ""}
            </Text>
            <Table striped withTableBorder withColumnBorders className="mono">
              <Table.Thead>
                <Table.Tr>
                  {set.columns.map((c, j) => (
                    <Table.Th key={j} style={{ whiteSpace: "nowrap" }}>{c.name} <Text span size="xs" c="dimmed">{c.type}</Text></Table.Th>
                  ))}
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {set.rows.map((row, r) => (
                  <Table.Tr key={r}>
                    {row.map((v, j) => <Table.Td key={j} className="cell">{v === null ? <span className="null">NULL</span> : v}</Table.Td>)}
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          </Tabs.Panel>
        ))}
      </Tabs>
    </Stack>
  );
}
