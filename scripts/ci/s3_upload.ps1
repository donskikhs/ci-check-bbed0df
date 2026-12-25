# Файлы прогона — в хранилище Cloud.ru, а не в хранилище GitHub (там 500 МБ на закрытые репозитории,
# переполнялось 28.11 и 09.12.2026). Отдельный проект Cloud.ru: ключ видит только корзину сборок, не корзину бота.
#
#   s3_upload.ps1 -Name screens -Path artifacts/screens,artifacts/tests
#
# Папки и несколько файлов упаковываются в <Name>.zip, один файл кладётся как есть. В журнал пишется строка
# «S3-ФАЙЛ <Name> <файл> <ссылка>» — временная ссылка на сутки; по ней скачивает cloud.sh на Mac (ключ там не нужен).
# Файлы старше 14 дней удаляются при каждой выгрузке.
#
# Окружение: CLOUDRU_S3_KEY_ID (переменная репозитория — «<tenant>:<key>», не секрет),
#            CLOUDRU_S3_SECRET (секрет репозитория), CLOUDRU_S3_BUCKET (по умолчанию donskikh-windows-builds).
param(
    [Parameter(Mandatory)] [string] $Name,
    [Parameter(Mandatory)] [string[]] $Path
)
$ErrorActionPreference = "Stop"
$endpoint = "https://s3.cloud.ru"
$bucket = if ($env:CLOUDRU_S3_BUCKET) { $env:CLOUDRU_S3_BUCKET } else { "donskikh-windows-builds" }
$env:AWS_ACCESS_KEY_ID = $env:CLOUDRU_S3_KEY_ID
$env:AWS_SECRET_ACCESS_KEY = $env:CLOUDRU_S3_SECRET
$env:AWS_DEFAULT_REGION = "ru-central-1"
# s3.cloud.ru подписан корнем GlobalSign Root R46, которого нет в наборе сертификатов aws CLI
# (на облачной Windows — «self-signed certificate in certificate chain»). Доверяем только ему: проверка не отключается.
$env:AWS_CA_BUNDLE = Join-Path $PSScriptRoot "globalsign-root-r46.pem"
if (-not $env:AWS_ACCESS_KEY_ID -or -not $env:AWS_SECRET_ACCESS_KEY) { throw "Нет ключа Cloud.ru (CLOUDRU_S3_KEY_ID / CLOUDRU_S3_SECRET)" }

$items = @($Path | Where-Object { Test-Path $_ } | ForEach-Object { Get-Item $_ })
if ($items.Count -eq 0) { Write-Host "S3: нечего выгружать для $Name"; return }

$prefix = "$($env:GITHUB_SHA.Substring(0, 7))-$($env:GITHUB_RUN_ID)-$($env:GITHUB_RUN_ATTEMPT)/$($env:GITHUB_WORKFLOW)"
if ($items.Count -eq 1 -and -not $items[0].PSIsContainer) {
    $file = $items[0].FullName
    $leaf = $items[0].Name
} else {
    $file = Join-Path $env:RUNNER_TEMP "$Name.zip"
    Remove-Item $file -ErrorAction SilentlyContinue
    # Одна папка — её содержимое (как в хранилище GitHub), несколько — сами папки и файлы.
    $sources = if ($items.Count -eq 1) { Join-Path $items[0].FullName "*" } else { $items | ForEach-Object { $_.FullName } }
    Compress-Archive -Path $sources -DestinationPath $file
    $leaf = "$Name.zip"
}
$key = "$prefix/$leaf"

# Корзина — при первой выгрузке. head-bucket при роли s3e.editor может не пройти, поэтому «уже есть» — не ошибка.
aws s3api head-bucket --bucket $bucket --endpoint-url $endpoint 2>$null
if ($LASTEXITCODE -ne 0) {
    $made = aws s3api create-bucket --bucket $bucket --endpoint-url $endpoint 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0) { Write-Host "S3: создана корзина $bucket" }
    elseif ($made -notmatch "BucketAlreadyOwnedByYou|BucketAlreadyExists") { throw "Корзина $bucket не создана: $made" }
}

aws s3 cp $file "s3://$bucket/$key" --endpoint-url $endpoint --only-show-errors
if ($LASTEXITCODE -ne 0) { throw "Выгрузка $leaf в Cloud.ru не удалась" }
$url = aws s3 presign "s3://$bucket/$key" --expires-in 86400 --endpoint-url $endpoint
if ($LASTEXITCODE -ne 0 -or -not $url) { throw "Ссылка на $leaf не получена" }
$mb = [math]::Round((Get-Item $file).Length / 1MB, 1)
Write-Host "S3-ФАЙЛ $Name $leaf $url"
Write-Host "S3: $leaf — $mb МБ"

# Уборка: файлы старше 14 дней (места в Cloud.ru хватает, но держать старые сборки незачем).
$cutoff = (Get-Date).ToUniversalTime().AddDays(-14)
try {
    $listed = aws s3api list-objects-v2 --bucket $bucket --endpoint-url $endpoint --output json | ConvertFrom-Json
    $old = @($listed.Contents | Where-Object { $_ -and ([datetime]$_.LastModified).ToUniversalTime() -lt $cutoff })
    foreach ($o in $old) { aws s3api delete-object --bucket $bucket --key $o.Key --endpoint-url $endpoint | Out-Null }
    if ($old.Count -gt 0) { Write-Host "S3: удалено старых файлов — $($old.Count)" }
} catch { Write-Host "S3: уборка старых файлов не удалась — $($_.Exception.Message)" }

# Шаг успешен, если файл выгружен и ссылка получена: сбой уборки не должен валить проверку.
exit 0
