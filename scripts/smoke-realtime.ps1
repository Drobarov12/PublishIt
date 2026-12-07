# End-to-end smoke test of Realtime (M6) against the local Docker stack.
# Usage (repo root, stack running):  pwsh scripts/smoke-realtime.ps1
# Creates table public.smoke_rt (RLS: owner only, in the realtime publication) and a test user, then checks
# Postgres Changes with RLS and broadcast over a real WebSocket.
$ErrorActionPreference = 'Stop'
$base = 'http://localhost:8000'
$compose = 'docker/docker-compose.yml'
$keys = docker compose -f $compose run --rm --no-deps publishit keys 2>$null | Where-Object { $_ -like 'eyJ*' }
$anon, $service = $keys[0], $keys[1]
function Sql($q) { $q | docker compose -f $compose exec -T db psql -U postgres -v ON_ERROR_STOP=1 -q }

Sql @"
drop table if exists public.smoke_rt;
create table public.smoke_rt (id bigint generated always as identity primary key, owner uuid not null, body text);
alter table public.smoke_rt enable row level security;
create policy own on public.smoke_rt for select to authenticated using (owner = auth.uid());
grant select on public.smoke_rt to authenticated;
alter publication publishit_realtime add table public.smoke_rt;
"@

$email = "realtime$(Get-Random)@example.com"
$user = Invoke-RestMethod -Method Post "$base/auth/v1/admin/users" -Headers @{ apikey = $service } -ContentType 'application/json' `
    -Body (@{ email = $email; password = 'correct-horse-1'; email_confirm = $true } | ConvertTo-Json)
$token = (Invoke-RestMethod -Method Post "$base/auth/v1/token?grant_type=password" -Headers @{ apikey = $anon } -ContentType 'application/json' `
    -Body (@{ email = $email; password = 'correct-horse-1' } | ConvertTo-Json)).access_token

$ws = [System.Net.WebSockets.ClientWebSocket]::new()
$ws.ConnectAsync([Uri]"ws://localhost:8000/realtime/v1?apikey=$anon", [Threading.CancellationToken]::None).Wait()
function Send($obj) {
    $json = $obj | ConvertTo-Json -Depth 10 -Compress
    Write-Host "-> $json"
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $ws.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, [Threading.CancellationToken]::None).Wait()
}
function Receive([int]$seconds = 10) {
    $buffer = [byte[]]::new(65536)
    $cts = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($seconds))
    $r = $ws.ReceiveAsync([ArraySegment[byte]]::new($buffer), $cts.Token).GetAwaiter().GetResult()
    $text = [Text.Encoding]::UTF8.GetString($buffer, 0, $r.Count)
    Write-Host "<- $text"
    return $text | ConvertFrom-Json
}
function Check($cond, $what) { if (-not $cond) { throw "FAILED: $what" } else { Write-Host "ok: $what" -ForegroundColor Green } }

try {
    Send @{ type = 'auth'; ref = '1'; payload = @{ token = $token } }
    Check (Receive).payload.ok 'auth accepted'

    Send @{ type = 'subscribe'; ref = '2'; channel = 'smoke'; payload = @{
        broadcast = @{ self = $true }
        changes = @(@{ schema = 'public'; table = 'smoke_rt'; event = '*' }) } }
    Check (Receive).payload.ok 'subscribed to public.smoke_rt'

    # A row of someone else (hidden by RLS), then the user's own row: the first change must be the user's.
    Sql "insert into public.smoke_rt (owner, body) values (gen_random_uuid(), 'not yours'); insert into public.smoke_rt (owner, body) values ('$($user.id)', 'yours');"
    $change = Receive
    Check ($change.type -eq 'change' -and $change.payload.record.body -eq 'yours') 'own INSERT delivered, other row hidden by RLS'

    Send @{ type = 'broadcast'; channel = 'smoke'; payload = @{ event = 'hello'; data = @{ n = 1 } } }
    Check ((Receive).payload.event -eq 'hello') 'client broadcast echoed (self: true)'

    $r = Invoke-RestMethod -Method Post "$base/realtime/v1/api/broadcast" -Headers @{ apikey = $service } -ContentType 'application/json' `
        -Body (@{ messages = @(@{ channel = 'smoke'; event = 'server'; data = @{ ok = $true } }) } | ConvertTo-Json -Depth 5)
    Check ($r.delivered -eq 1) 'HTTP broadcast accepted'
    Check ((Receive).payload.event -eq 'server') 'HTTP broadcast received'

    Send @{ type = 'ping'; ref = '9' }
    Check ((Receive).type -eq 'pong') 'ping -> pong'
    Write-Host "Realtime smoke test passed" -ForegroundColor Green
}
finally {
    $ws.Dispose()
    Sql "alter publication publishit_realtime drop table public.smoke_rt; drop table public.smoke_rt;"
}
