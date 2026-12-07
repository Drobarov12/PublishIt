import { useState } from "react";
import { ActionIcon, Alert, Badge, Button, Code, CopyButton, Group, Paper, Stack, Table, Text, Title, Tooltip } from "@mantine/core";
import { useQuery } from "@tanstack/react-query";
import { IconCheck, IconCopy } from "@tabler/icons-react";
import { api, errorMessage, meta } from "../api";
import type { StudioConfig } from "../types";
import { formatBytes, quickstart } from "../util";

export function Settings() {
  const config = useQuery({ queryKey: ["config"], queryFn: () => api.get<StudioConfig>(meta("config")) });
  const [revealed, setRevealed] = useState(false);
  if (config.error) return <Alert color="red">{errorMessage(config.error)}</Alert>;
  const c = config.data;
  if (!c) return null;

  return (
    <Stack maw={900}>
      <Title order={3}>API</Title>
      <Paper withBorder p="md">
        <Stack>
          <Secret label="URL" value={c.public_url} />
          <Secret label="anon key" value={c.anon_key} description="Safe in apps and browsers. RLS policies protect your data." />
          <Secret label="service_role key" value={c.service_role_key} hidden={!revealed}
            description="Bypasses RLS. Only for servers you control: never put it in an app or a browser." />
          {!revealed && <Button variant="light" color="red" w="fit-content" onClick={() => setRevealed(true)}>Reveal service_role key</Button>}
        </Stack>
      </Paper>

      <Title order={4}>Quick start</Title>
      <Code block>{quickstart(c.public_url, c.anon_key)}</Code>

      <Title order={4}>Server settings</Title>
      <Text size="sm" c="dimmed">These come from environment variables (docs/11-deployment.md). Change them there and restart.</Text>
      <Table withTableBorder>
        <Table.Tbody>
          <Row label="JWT expiry" value={`${c.jwt_expiry} s`} />
          <Row label="Exposed schemas" value={c.rest_schemas.join(", ")} />
          <Row label="Max rows per request" value={String(c.rest_max_rows)} />
          <Row label="Auto-enable RLS on new tables" value={<OnOff on={c.auto_enable_rls} />} />
          <Row label="Signups" value={<OnOff on={c.auth.signup_enabled} />} />
          <Row label="Email confirmation" value={c.auth.autoconfirm ? <Badge color="yellow">skipped (autoconfirm)</Badge> : <Badge color="teal">required</Badge>} />
          <Row label="SMTP" value={<OnOff on={c.auth.smtp_configured} onText="configured" offText="not configured" />} />
          <Row label="Site URL" value={c.auth.site_url} />
          <Row label="Redirect allowlist" value={c.auth.redirect_allowlist.join(", ") || "—"} />
          <Row label="Max upload size" value={formatBytes(c.storage.max_file_size)} />
          <Row label="Realtime" value={c.realtime.enabled ? c.realtime.status ?? "unknown" : "disabled"} />
        </Table.Tbody>
      </Table>
    </Stack>
  );
}

function Secret({ label, value, description, hidden }: { label: string; value: string; description?: string; hidden?: boolean }) {
  return (
    <Stack gap={2}>
      <Text size="sm" fw={600}>{label}</Text>
      {description && <Text size="xs" c="dimmed">{description}</Text>}
      <Group gap="xs" wrap="nowrap">
        <Code style={{ flex: 1, overflowWrap: "anywhere" }}>{hidden ? "•".repeat(40) : value}</Code>
        {!hidden && (
          <CopyButton value={value}>
            {({ copied, copy }) => (
              <Tooltip label={copied ? "Copied" : "Copy"}>
                <ActionIcon variant="subtle" onClick={copy} aria-label={`Copy ${label}`}>{copied ? <IconCheck size={16} /> : <IconCopy size={16} />}</ActionIcon>
              </Tooltip>
            )}
          </CopyButton>
        )}
      </Group>
    </Stack>
  );
}

function Row({ label, value }: { label: string; value: React.ReactNode }) {
  return <Table.Tr><Table.Td w={260}>{label}</Table.Td><Table.Td>{value}</Table.Td></Table.Tr>;
}

function OnOff({ on, onText = "on", offText = "off" }: { on: boolean; onText?: string; offText?: string }) {
  return <Badge color={on ? "teal" : "gray"}>{on ? onText : offText}</Badge>;
}
