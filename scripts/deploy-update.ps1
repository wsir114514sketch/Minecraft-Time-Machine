param(
    [string]$ServerHost = "root@47.100.174.241",
    [string]$SshKey = "$env:USERPROFILE\.ssh\layudown_deploy",
    [string]$RemoteDir = "/var/www/app-layudown/mc-time-machine",
    [string]$PublicBaseUrl = "https://app.layudown.cn/mc-time-machine",
    [string]$Version = "",
    [string]$Changelog = "",
    [string]$GitHubMirrorUrl = "",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$CsprojPath = Join-Path $RepoRoot "源码\McBackupManager.csproj"
$RootExePath = Join-Path $RepoRoot "Minecraft时光机.exe"
$PublishDir = Join-Path $RepoRoot "源码\bin\publish"

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$proj = Get-Content -Path $CsprojPath -Encoding UTF8
    $Version = ($proj.Project.PropertyGroup.Version | Select-Object -First 1).Trim()
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "Cannot determine version from $CsprojPath"
}

if ([string]::IsNullOrWhiteSpace($Changelog)) {
    $Changelog = "- 支持放在游戏版本目录任意深度自动识别，也支持放在 PCL / HMCL / Prism 等启动器总目录统一管理多版本`n- 升级全电脑通用目录扫描，支持主流启动器配置与可折叠分类面板`n- 托盘静默守护自动识别启动中的游戏版本并开启定时与退出备份`n- 新增 app.layudown.cn 国内高速在线检查更新与 SHA-256 校验安全更新（支持 GitHub 自动回退）"
}

if ([string]::IsNullOrWhiteSpace($GitHubMirrorUrl)) {
    $GitHubMirrorUrl = "https://github.com/wsir114514sketch/Minecraft-Time-Machine/releases/download/v$Version/Minecraft-Time-Machine-v$Version.exe"
}

if (-not $SkipPublish) {
    Get-Process -Name "Minecraft时光机" -ErrorAction SilentlyContinue | Stop-Process -Force
    dotnet publish $CsprojPath -c Release -r win-x64 -o $PublishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
    Copy-Item -Path (Join-Path $PublishDir "Minecraft时光机.exe") -Destination $RootExePath -Force
    Remove-Item -Path $PublishDir -Recurse -Force
}

if (-not (Test-Path $RootExePath)) {
    throw "Executable not found: $RootExePath"
}
if (-not (Test-Path $SshKey)) {
    throw "SSH key not found: $SshKey"
}

$exeInfo = Get-Item $RootExePath
$sha256 = (Get-FileHash -Path $RootExePath -Algorithm SHA256).Hash.ToLowerInvariant()
$publishedAt = [DateTimeOffset]::Now.ToString("yyyy-MM-ddTHH:mm:sszzz")

$manifest = [ordered]@{
    version     = $Version
    publishedAt = $publishedAt
    changelog   = $Changelog
    downloadUrl = "$PublicBaseUrl/MinecraftTimeMachine-latest.exe"
    mirrorUrls  = @($GitHubMirrorUrl)
    sha256      = $sha256
    sizeBytes   = [long]$exeInfo.Length
}

$tmpDir = Join-Path $env:TEMP ("mc-deploy-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null
try {
    $localJson = Join-Path $tmpDir "latest.json"
    $jsonText = $manifest | ConvertTo-Json -Depth 4
    [System.IO.File]::WriteAllText($localJson, $jsonText, [System.Text.UTF8Encoding]::new($false))

    $remoteExeTmp = "$RemoteDir/MinecraftTimeMachine-latest.exe.tmp"
    $remoteExeFinal = "$RemoteDir/MinecraftTimeMachine-latest.exe"
    $remoteJsonTmp = "$RemoteDir/latest.json.tmp"
    $remoteJsonFinal = "$RemoteDir/latest.json"

    Write-Host "Uploading v$Version ($($exeInfo.Length) bytes, sha256=$sha256) to $ServerHost ..."
    ssh -i $SshKey -o BatchMode=yes $ServerHost "mkdir -p '$RemoteDir'"
    if ($LASTEXITCODE -ne 0) { throw "Remote mkdir failed" }

    scp -i $SshKey -o BatchMode=yes $RootExePath "${ServerHost}:${remoteExeTmp}"
    if ($LASTEXITCODE -ne 0) { throw "scp exe failed" }

    scp -i $SshKey -o BatchMode=yes $localJson "${ServerHost}:${remoteJsonTmp}"
    if ($LASTEXITCODE -ne 0) { throw "scp latest.json failed" }

    $finalizeCmd = "chmod 644 '$remoteExeTmp' '$remoteJsonTmp' && mv -f '$remoteExeTmp' '$remoteExeFinal' && mv -f '$remoteJsonTmp' '$remoteJsonFinal' && find '$RemoteDir' -maxdepth 1 -type f ! -name 'latest.json' ! -name 'MinecraftTimeMachine-latest.exe' -delete && ls -la '$RemoteDir'"
    ssh -i $SshKey -o BatchMode=yes $ServerHost $finalizeCmd
    if ($LASTEXITCODE -ne 0) { throw "Remote atomic swap failed" }

    Write-Host "Deployed successfully to $PublicBaseUrl"
}
finally {
    Remove-Item -Path $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
}
