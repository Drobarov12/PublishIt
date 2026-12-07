import { useState } from "react";
import { Accordion, Badge, Code, Group, Select, Stack, Text, Title } from "@mantine/core";
import { useQuery } from "@tanstack/react-query";
import { api, meta } from "../api";
import type { FunctionInfo, SchemaInfo } from "../types";

export function Functions() {
  const [schema, setSchema] = useState("public");
  const schemas = useQuery({ queryKey: ["schemas"], queryFn: () => api.get<SchemaInfo[]>(meta("schemas")) });
  const functions = useQuery({
    queryKey: ["functions", schema],
    queryFn: () => api.get<FunctionInfo[]>(meta(`functions?schema=${encodeURIComponent(schema)}`)),
  });

  return (
    <Stack>
      <Group justify="space-between">
        <Title order={3}>Database functions</Title>
        <Select data={(schemas.data ?? []).map((s) => s.name)} value={schema} onChange={(v) => v && setSchema(v)} allowDeselect={false} w={200} />
      </Group>
      <Text size="sm" c="dimmed">
        Functions in exposed schemas can be called with <Code>POST /rest/v1/rpc/name</Code>. Create or change them in the SQL editor.
      </Text>
      {functions.data?.length === 0 && <Text c="dimmed">No functions in {schema}.</Text>}
      <Accordion variant="separated">
        {functions.data?.map((f) => (
          <Accordion.Item key={f.id} value={String(f.id)}>
            <Accordion.Control>
              <Group gap="xs">
                <Text fw={600} className="mono">{f.name}({f.arguments})</Text>
                <Text size="sm" c="dimmed">→ {f.result}</Text>
                <Badge size="xs" variant="light">{f.language}</Badge>
                <Badge size="xs" variant="light" color="gray">{f.volatility}</Badge>
                {f.security_definer && <Badge size="xs" color="orange">security definer</Badge>}
              </Group>
            </Accordion.Control>
            <Accordion.Panel><Code block>{f.definition}</Code></Accordion.Panel>
          </Accordion.Item>
        ))}
      </Accordion>
    </Stack>
  );
}
