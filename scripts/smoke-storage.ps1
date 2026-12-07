# End-to-end smoke test of Storage (M5) against the local Docker stack.
# Usage (repo root, stack running):  pwsh scripts/smoke-storage.ps1
# Creates buckets smoke-private / smoke-public, two policies and a test user, and removes the buckets again.
$ErrorActionPreference = 'Stop'
$base = 'http://localhost:8000'
$compose = 'docker/docker-compose.yml'
$keys = docker compose -f $compose run --rm --no-deps publishit keys 2>$null | Where-Object { $_ -like 'eyJ*' }
$anon, $service = $keys[0], $keys[1]
function Sql($q) { $q | docker compose -f $compose exec -T db psql -U postgres -v ON_ERROR_STOP=1 -q }
function Call($method, $path, $token, $body, $contentType = 'application/json', [hashtable]$extra = @{}, [switch]$NoKey) {
    $h = @{}
    if (-not $NoKey) { $h.apikey = $anon }
    if ($token) { $h.Authorization = "Bearer $token" }
    foreach ($k in $extra.Keys) { $h[$k] = $extra[$k] }
    $p = @{ Method = $method; Uri = "$base$path"; Headers = $h; SkipHttpErrorCheck = $true }
    if ($body) { $p.Body = $body; $p.ContentType = $contentType }
    $r = Invoke-WebRequest @p
    $text = if ($r.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($r.Content) } else { $r.Content }
    Write-Host "$method $path -> $($r.StatusCode) $text"
    return $r
}

Sql @"
delete from storage.objects where bucket_id in ('smoke-private', 'smoke-public');
delete from storage.buckets where id in ('smoke-private', 'smoke-public');
drop policy if exists smoke_own on storage.objects;
drop policy if exists smoke_public_upload on storage.objects;
create policy smoke_own on storage.objects for all to authenticated
  using (bucket_id = 'smoke-private' and (storage.foldername(name))[1] = auth.uid()::text)
  with check (bucket_id = 'smoke-private' and (storage.foldername(name))[1] = auth.uid()::text);
create policy smoke_public_upload on storage.objects for insert to authenticated with check (bucket_id = 'smoke-public');
"@

$email = "storage$(Get-Random)@example.com"
$user = Invoke-RestMethod -Method Post "$base/auth/v1/admin/users" -Headers @{ apikey = $service } -ContentType 'application/json' `
    -Body (@{ email = $email; password = 'correct-horse-1'; email_confirm = $true } | ConvertTo-Json)
$t = (Invoke-RestMethod -Method Post "$base/auth/v1/token?grant_type=password" -Headers @{ apikey = $anon } -ContentType 'application/json' `
    -Body (@{ email = $email; password = 'correct-horse-1' } | ConvertTo-Json)).access_token
$uid = $user.id

$null = Call POST '/storage/v1/bucket' $service '{"id":"smoke-private"}'
$null = Call POST '/storage/v1/bucket' $service '{"id":"smoke-public","public":true,"allowed_mime_types":["image/*"],"file_size_limit":"1MB"}'
$null = Call POST "/storage/v1/object/smoke-private/$uid/hello.txt" $t 'hello from storage' 'text/plain'
$null = Call GET "/storage/v1/object/smoke-private/$uid/hello.txt" $t
$null = Call GET "/storage/v1/object/smoke-private/$uid/hello.txt" $null
$null = Call POST "/storage/v1/object/smoke-private/someone-else/x.txt" $t 'nope' 'text/plain'
$null = Call POST '/storage/v1/object/smoke-public/logo.png' $t 'not really a png' 'image/png'
$null = Call GET '/storage/v1/object/public/smoke-public/logo.png' $null -NoKey
$null = Call POST '/storage/v1/object/smoke-public/notes.txt' $t 'text' 'text/plain'
$signed = (Call POST "/storage/v1/object/sign/smoke-private/$uid/hello.txt" $t '{"expires_in":60}').Content | ConvertFrom-Json
$null = Call GET ($signed.signed_url -replace [regex]::Escape($base), '') $null -NoKey
$null = Call POST '/storage/v1/object/list/smoke-private' $t "{`"prefix`":`"$uid`"}"
$null = Call POST '/storage/v1/bucket/smoke-private/empty' $service
$null = Call POST '/storage/v1/bucket/smoke-public/empty' $service
$null = Call DELETE '/storage/v1/bucket/smoke-private' $service
$null = Call DELETE '/storage/v1/bucket/smoke-public' $service
Sql "drop policy smoke_own on storage.objects; drop policy smoke_public_upload on storage.objects;"
