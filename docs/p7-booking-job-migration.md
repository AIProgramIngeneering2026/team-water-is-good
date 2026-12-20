# Перенос тестовой BookingJob между экземплярами PostgreSQL

Источник и получатель — два временных экземпляра PostgreSQL 17 с отдельными томами. Проверка переносит целиком небольшую синтетическую базу: Job, поездку, бронь и историю миграций EF Core. Схему источника создаёт API своими штатными миграциями. API получателя запускается после восстановления и также применяет штатные миграции. Не используйте для этой проверки базы с пользовательскими данными.

## Подготовка источника

Выполните из корня NVKDrive в PowerShell 7.4 или новее с Docker Compose и .NET 10 SDK.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:NVKDRIVE_POSTGRES_PORT = '0'
docker compose -p nvkdrive-p7-source up -d --wait postgres
docker compose -p nvkdrive-p7-target up -d --wait postgres
$sourceAddress = (docker compose -p nvkdrive-p7-source port postgres 5432).Trim()
$targetAddress = (docker compose -p nvkdrive-p7-target port postgres 5432).Trim()
$sourcePort = $sourceAddress.Split(':')[-1]
$targetPort = $targetAddress.Split(':')[-1]
```

Запустите API источника во втором терминале. Подставьте значение `$sourcePort` вместо `<SOURCE_PORT>`. Настройки подписи предназначены только для этого локального сценария.

```powershell
$env:ConnectionStrings__Bookings = 'Host=127.0.0.1;Port=<SOURCE_PORT>;Database=nvkdrive;Username=nvkdrive;Password=nvkdrive-dev'
$env:Bookings__SeedDemoTrip = 'true'
$env:Jwt__Issuer = 'p7-migration'
$env:Jwt__Audience = 'p7-migration'
$env:Jwt__SigningKey = 'p7-demo-signing-key-only-for-local-testing'
dotnet run --project src/NVKDrive.Api --no-launch-profile -- --urls http://127.0.0.1:51871
```

После сообщения API о начале прослушивания создайте Job из первого терминала. Короткоживущий JWT используется для обоих обращений к API.

```powershell
function ConvertTo-Base64Url([byte[]]$bytes) {
    [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function New-DemoToken {
    $utf8 = [Text.Encoding]::UTF8
    $header = ConvertTo-Base64Url ($utf8.GetBytes('{"alg":"HS256","typ":"JWT"}'))
    $claims = @{
        iss = 'p7-migration'
        aud = 'p7-migration'
        sub = '30000000-0000-0000-0000-000000000001'
        exp = [DateTimeOffset]::UtcNow.AddMinutes(10).ToUnixTimeSeconds()
    } | ConvertTo-Json -Compress
    $payload = ConvertTo-Base64Url ($utf8.GetBytes($claims))
    $unsigned = "$header.$payload"
    $key = $utf8.GetBytes('p7-demo-signing-key-only-for-local-testing')
    $signature = ConvertTo-Base64Url ([Security.Cryptography.HMACSHA256]::HashData($key, $utf8.GetBytes($unsigned)))
    "$unsigned.$signature"
}

$headers = @{
    Authorization = "Bearer $(New-DemoToken)"
    'Idempotency-Key' = [guid]::NewGuid().ToString()
}
$body = @{
    operation = 'CREATE_BOOKING'
    tripId = '10000000-0000-0000-0000-000000000001'
    seatCount = 1
    bookingForOthers = $false
} | ConvertTo-Json -Compress
$created = Invoke-RestMethod -Method Post -Uri http://127.0.0.1:51871/jobs `
    -Headers $headers -ContentType application/json -Body $body -StatusCodeVariable createStatus
if ($createStatus -ne 201 -or -not $created.id -or $created.status -ne 'CONFIRMED') {
    throw 'Expected HTTP 201 and a confirmed synthetic booking Job.'
}
$jobId = $created.id
$created | Select-Object id, status
```

## Перенос и проверка

Остановите API источника сочетанием Ctrl+C. В первом терминале создайте архив, скопируйте его получателю и восстановите в его пустую базу. Перед повтором нужен новый пустой набор томов.

```powershell
$archive = Join-Path ([IO.Path]::GetTempPath()) "nvkdrive-p7-$([guid]::NewGuid()).dump"
try {
    docker compose -p nvkdrive-p7-source exec -T postgres pg_dump -U nvkdrive -Fc -f /tmp/p7.dump nvkdrive
    docker compose -p nvkdrive-p7-source cp 'postgres:/tmp/p7.dump' $archive
    docker compose -p nvkdrive-p7-target cp $archive 'postgres:/tmp/p7.dump'
    docker compose -p nvkdrive-p7-target exec -T postgres pg_restore -U nvkdrive -d nvkdrive --single-transaction --exit-on-error /tmp/p7.dump
} finally {
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
}
```

Во втором терминале переключите строку подключения на значение `$targetPort` и запустите API получателя.

```powershell
$env:ConnectionStrings__Bookings = 'Host=127.0.0.1;Port=<TARGET_PORT>;Database=nvkdrive;Username=nvkdrive;Password=nvkdrive-dev'
$env:Bookings__SeedDemoTrip = 'false'
dotnet run --project src/NVKDrive.Api --no-launch-profile -- --urls http://127.0.0.1:51872
```

В первом терминале проверьте исходные идентификатор Job, статус и идентификатор брони через API получателя.

```powershell
$authorization = @{ Authorization = "Bearer $(New-DemoToken)" }
$restored = Invoke-RestMethod -Uri "http://127.0.0.1:51872/jobs/$jobId" `
    -Headers $authorization -StatusCodeVariable getStatus
if ($getStatus -ne 200 -or $restored.id -ne $jobId -or $restored.status -ne $created.status -or
    -not $created.result.bookingId -or $restored.result.bookingId -ne $created.result.bookingId) {
    throw 'The target API did not return the same confirmed booking Job.'
}
[pscustomobject]@{
    CreateStatus = $createStatus
    ReadStatus = $getStatus
    JobId = $restored.id
    BookingId = $restored.result.bookingId
    JobStatus = $restored.status
}
```

Запишите фактический вывод. Ожидается HTTP 201 на источнике, HTTP 200 на получателе и совпадение идентификаторов Job и брони при статусе `CONFIRMED`.

Остановите API получателя через Ctrl+C. Удалите только выделенные для сценария контейнеры и тома.

```powershell
docker compose -p nvkdrive-p7-source down -v
docker compose -p nvkdrive-p7-target down -v
```
