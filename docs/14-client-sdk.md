# 14 – Client SDK (`publishit-js`)

Decision D-002: we write **our own** TypeScript SDK. The REST, Auth and Storage HTTP APIs stay
supabase-compatible, so **supabase-js also works** for those three. Realtime uses our own protocol (D-010),
so realtime is only available through publishit-js.

## Goals

- One package, `@publishit/client`, that works in the browser, Node 18+, Deno and React Native (fetch + WebSocket only, no Node-only APIs).
- An API that feels familiar to supabase-js users, but we are free to simplify it.
- Fully typed. Later: types generated from the DB schema (`publishit gen types`).
- Small: no heavy dependencies, tree-shakeable.

## Shape (draft)

```ts
import { createClient } from '@publishit/client'

const pi = createClient('https://api.example.com', ANON_KEY)

// Auth
await pi.auth.signUp({ email, password })
await pi.auth.signInWithPassword({ email, password })
pi.auth.onAuthStateChange((event, session) => { ... })
await pi.auth.signOut()

// REST (query builder → PostgREST-style URL)
const { data, error } = await pi
  .from('todos')
  .select('id, title, author:profiles(username)')
  .eq('done', false)
  .order('created_at', { ascending: false })
  .limit(20)

await pi.from('todos').insert({ title: 'x' }).select()
await pi.rpc('increment', { row_id: 1 })

// Storage
await pi.storage.from('avatars').upload(`${userId}/me.png`, file, { upsert: true })
const { data: url } = await pi.storage.from('avatars').createSignedUrl(path, 60)

// Realtime (our protocol)
const sub = pi.realtime
  .channel('room:5')
  .onChange({ table: 'messages', event: 'INSERT', filter: 'room_id=eq.5' }, (c) => { ... })
  .onBroadcast('typing', (msg) => { ... })
  .subscribe()

sub.broadcast('typing', { user: 'ana' })
sub.unsubscribe()
```

## Modules

| Module | Responsibility |
|---|---|
| `core` | Config, fetch wrapper (adds `apikey` and `Authorization`), unified `{ data, error }` results |
| `auth` | Session storage (pluggable: localStorage, memory, AsyncStorage), auto refresh before expiry, auth events |
| `rest` | Query builder that serializes to the URL grammar in [05](05-rest-api.md) |
| `storage` | Bucket/object calls ([08](08-storage.md)) |
| `realtime` | WebSocket connection, reconnect with backoff, heartbeat, re-subscribe after reconnect, token refresh on the socket ([09](09-realtime.md)) |

Auth and Realtime are connected: when the session refreshes, the client sends the new token on the open socket.

## Repo location

```
clients/
  js/            # @publishit/client (TypeScript, built with tsup, tested with vitest)
```

Later: a .NET client (`PublishIt.Client`) for server-side C# apps.

## Testing

- Unit: the query builder produces the expected URLs.
- Integration: runs against a PublishIt started in Docker, in the same CI job as the compat tests ([12](12-testing.md)).

## Later
Type generation from the schema, a .NET client, a Dart/Flutter client, React hooks package.
