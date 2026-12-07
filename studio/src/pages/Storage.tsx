import { useState } from "react";
import { ActionIcon, Alert, Anchor, Badge, Breadcrumbs, Button, Checkbox, FileButton, Group, Modal, NavLink, NumberInput, ScrollArea, Stack, Table, TagsInput, Text, TextInput, Title, Tooltip } from "@mantine/core";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { notifications } from "@mantine/notifications";
import { modals } from "@mantine/modals";
import { useNavigate, useParams } from "react-router";
import { IconDownload, IconFolder, IconFile, IconLink, IconPlus, IconTrash, IconUpload } from "@tabler/icons-react";
import { api, encodePath, errorMessage, proxy, request } from "../api";
import type { Bucket, StorageItem } from "../types";
import { formatBytes } from "../util";

export function Storage() {
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const params = useParams();
  const bucket = params.bucket;
  const prefix = params["*"] ? params["*"].replace(/\/?$/, "/") : "";
  const [creating, setCreating] = useState(false);
  const [uploading, setUploading] = useState(false);

  const buckets = useQuery({ queryKey: ["buckets"], queryFn: () => api.get<Bucket[]>(proxy.storage("bucket")) });
  const items = useQuery({
    queryKey: ["objects", bucket, prefix],
    enabled: !!bucket,
    queryFn: () => api.post<StorageItem[]>(proxy.storage(`object/list/${encodeURIComponent(bucket!)}`), {
      prefix, limit: 1000, sort_by: { column: "name", order: "asc" },
    }),
  });
  const current = buckets.data?.find((b) => b.id === bucket);
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["objects", bucket] });
  const go = (path: string) => navigate(`/storage/${encodeURIComponent(bucket!)}/${path}`);

  const upload = async (files: File[]) => {
    if (!bucket || files.length === 0) return;
    setUploading(true);
    try {
      for (const file of files) {
        await request("POST", proxy.storage(`object/${encodeURIComponent(bucket)}/${encodePath(prefix + file.name)}`), undefined, {
          rawBody: file, headers: { "Content-Type": file.type || "application/octet-stream", "x-upsert": "true" },
        });
      }
      notifications.show({ message: `${files.length} file(s) uploaded`, color: "teal" });
      refresh();
    } catch (e) {
      notifications.show({ message: errorMessage(e), color: "red" });
    } finally {
      setUploading(false);
    }
  };

  const objectPath = (item: StorageItem) => `${encodeURIComponent(bucket!)}/${encodePath(prefix + item.name)}`;

  // Downloads go through the session proxy; the browser receives the bytes as a blob.
  const download = async (item: StorageItem) => {
    const res = await fetch(proxy.storage(`object/${objectPath(item)}`), { headers: { "X-PublishIt-Studio": "1" } });
    if (!res.ok) { notifications.show({ message: `Download failed (${res.status})`, color: "red" }); return; }
    const url = URL.createObjectURL(await res.blob());
    const a = document.createElement("a");
    a.href = url;
    a.download = item.name;
    a.click();
    URL.revokeObjectURL(url);
  };

  const copyUrl = async (item: StorageItem) => {
    try {
      let url: string;
      if (current?.public) {
        url = `${window.location.origin}/storage/v1/object/public/${objectPath(item)}`;
      } else {
        const signed = await api.post<{ signed_url: string }>(proxy.storage(`object/sign/${objectPath(item)}`), { expires_in: 3600 });
        url = signed.signed_url;
      }
      await navigator.clipboard.writeText(url);
      notifications.show({ message: current?.public ? "Public URL copied" : "Signed URL (valid 1 hour) copied", color: "teal" });
    } catch (e) {
      notifications.show({ message: errorMessage(e), color: "red" });
    }
  };

  const remove = (item: StorageItem) => modals.openConfirmModal({
    title: `Delete ${item.name}?`,
    labels: { confirm: "Delete", cancel: "Cancel" },
    confirmProps: { color: "red" },
    onConfirm: async () => {
      try {
        await api.del(proxy.storage(`object/${objectPath(item)}`));
        refresh();
      } catch (e) {
        notifications.show({ message: errorMessage(e), color: "red" });
      }
    },
  });

  const deleteBucket = (b: Bucket) => modals.openConfirmModal({
    title: `Delete bucket ${b.id}?`,
    children: <Text size="sm">All files in the bucket are deleted first. This cannot be undone.</Text>,
    labels: { confirm: "Empty and delete", cancel: "Cancel" },
    confirmProps: { color: "red" },
    onConfirm: async () => {
      try {
        await api.post(proxy.storage(`bucket/${encodeURIComponent(b.id)}/empty`));
        await api.del(proxy.storage(`bucket/${encodeURIComponent(b.id)}`));
        await queryClient.invalidateQueries({ queryKey: ["buckets"] });
        navigate("/storage");
      } catch (e) {
        notifications.show({ message: errorMessage(e), color: "red" });
      }
    },
  });

  const crumbs = prefix.split("/").filter(Boolean);

  return (
    <Group align="flex-start" wrap="nowrap" h="calc(100vh - 84px)">
      <Stack w={220} miw={220} gap="xs">
        <Group justify="space-between">
          <Title order={5}>Buckets</Title>
          <Tooltip label="New bucket"><ActionIcon variant="subtle" aria-label="New bucket" onClick={() => setCreating(true)}><IconPlus size={16} /></ActionIcon></Tooltip>
        </Group>
        {buckets.data?.map((b) => (
          <NavLink key={b.id} label={b.id} active={b.id === bucket} onClick={() => navigate(`/storage/${encodeURIComponent(b.id)}`)}
            rightSection={b.public ? <Badge size="xs" variant="light">public</Badge> : undefined} />
        ))}
        {buckets.data?.length === 0 && <Text size="sm" c="dimmed">No buckets yet.</Text>}
      </Stack>

      <Stack style={{ flex: 1, minWidth: 0 }} h="100%">
        {!bucket && <Text c="dimmed">Pick a bucket, or create one.</Text>}
        {current && (
          <>
            <Group justify="space-between">
              <Breadcrumbs>
                <Anchor onClick={() => go("")}>{current.id}</Anchor>
                {crumbs.map((c, i) => <Anchor key={i} onClick={() => go(crumbs.slice(0, i + 1).join("/") + "/")}>{c}</Anchor>)}
              </Breadcrumbs>
              <Group gap="xs">
                <Text size="xs" c="dimmed">
                  {current.public ? "Public" : "Private"} · limit {formatBytes(current.file_size_limit)} · {current.allowed_mime_types?.join(", ") ?? "any type"}
                </Text>
                <FileButton onChange={upload} multiple>
                  {(props) => <Button {...props} size="xs" leftSection={<IconUpload size={14} />} loading={uploading}>Upload</Button>}
                </FileButton>
                <Button size="xs" color="red" variant="light" onClick={() => deleteBucket(current)}>Delete bucket</Button>
              </Group>
            </Group>
            <Text size="xs" c="dimmed">Uploads go to the current folder and replace files with the same name. Studio acts as service_role, so storage policies do not apply here.</Text>
            {items.error && <Alert color="red">{errorMessage(items.error)}</Alert>}
            <ScrollArea style={{ flex: 1 }}>
              <Table highlightOnHover withTableBorder>
                <Table.Thead>
                  <Table.Tr><Table.Th>Name</Table.Th><Table.Th>Size</Table.Th><Table.Th>Type</Table.Th><Table.Th>Updated</Table.Th><Table.Th /></Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {items.data?.map((item) => item.id === null ? (
                    <Table.Tr key={"d:" + item.name} className="clickable-row" onClick={() => go(prefix + item.name + "/")}>
                      <Table.Td><Group gap={6}><IconFolder size={16} />{item.name}</Group></Table.Td>
                      <Table.Td /><Table.Td /><Table.Td /><Table.Td />
                    </Table.Tr>
                  ) : (
                    <Table.Tr key={item.id}>
                      <Table.Td><Group gap={6}><IconFile size={16} />{item.name}</Group></Table.Td>
                      <Table.Td>{formatBytes(item.metadata?.size)}</Table.Td>
                      <Table.Td>{item.metadata?.mimetype}</Table.Td>
                      <Table.Td>{item.updated_at ? new Date(item.updated_at).toLocaleString() : ""}</Table.Td>
                      <Table.Td>
                        <Group gap={4} justify="flex-end" wrap="nowrap">
                          <Tooltip label="Download"><ActionIcon variant="subtle" aria-label="Download" onClick={() => download(item)}><IconDownload size={14} /></ActionIcon></Tooltip>
                          <Tooltip label={current.public ? "Copy public URL" : "Copy signed URL"}><ActionIcon variant="subtle" aria-label="Copy URL" onClick={() => copyUrl(item)}><IconLink size={14} /></ActionIcon></Tooltip>
                          <Tooltip label="Delete"><ActionIcon variant="subtle" color="red" aria-label="Delete" onClick={() => remove(item)}><IconTrash size={14} /></ActionIcon></Tooltip>
                        </Group>
                      </Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
              {items.data?.length === 0 && <Text size="sm" c="dimmed" p="sm">Empty folder.</Text>}
            </ScrollArea>
          </>
        )}
      </Stack>
      <CreateBucketModal opened={creating} onClose={() => setCreating(false)} onCreated={(id) => navigate(`/storage/${encodeURIComponent(id)}`)} />
    </Group>
  );
}

function CreateBucketModal({ opened, onClose, onCreated }: { opened: boolean; onClose: () => void; onCreated: (id: string) => void }) {
  const queryClient = useQueryClient();
  const [id, setId] = useState("");
  const [isPublic, setPublic] = useState(false);
  const [limitMb, setLimitMb] = useState<number | string>("");
  const [types, setTypes] = useState<string[]>([]);
  const [error, setError] = useState<string | null>(null);

  const create = async () => {
    setError(null);
    try {
      await api.post(proxy.storage("bucket"), {
        id, public: isPublic,
        file_size_limit: limitMb === "" ? null : Math.round(Number(limitMb) * 1024 * 1024),
        allowed_mime_types: types.length ? types : null,
      });
      await queryClient.invalidateQueries({ queryKey: ["buckets"] });
      setId(""); setPublic(false); setLimitMb(""); setTypes([]);
      onClose();
      onCreated(id);
    } catch (e) {
      setError(errorMessage(e));
    }
  };

  return (
    <Modal opened={opened} onClose={onClose} title="New bucket">
      <Stack>
        {error && <Alert color="red">{error}</Alert>}
        <TextInput label="Name" description="Lowercase letters, digits, - and _" value={id} onChange={(e) => setId(e.currentTarget.value)} required data-autofocus />
        <Checkbox label="Public: anyone can download files by URL (uploads still need a policy)" checked={isPublic} onChange={(e) => setPublic(e.currentTarget.checked)} />
        <NumberInput label="File size limit (MB)" description="Empty = the server limit" value={limitMb} onChange={setLimitMb} min={0} />
        <TagsInput label="Allowed MIME types" description="Empty = any. Wildcards like image/* work" value={types} onChange={setTypes} />
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>Cancel</Button>
          <Button onClick={create} disabled={!id}>Create bucket</Button>
        </Group>
      </Stack>
    </Modal>
  );
}
