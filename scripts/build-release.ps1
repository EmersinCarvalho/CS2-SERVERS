param(
    [string]$Version = "2.2.10",
    [string]$NumericVersion = "2.2.10.0",
    [string]$PublishSubDir = "",
    [switch]$SkipTests,
    [switch]$IncludePortableZip
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $dotnet = $null
    if ($env:DOTNET_ROOT -and (Test-Path (Join-Path $env:DOTNET_ROOT "dotnet.exe"))) {
        $dotnet = Join-Path $env:DOTNET_ROOT "dotnet.exe"
    }
    elseif (Test-Path (Join-Path $repoRoot ".dotnet\dotnet.exe")) {
        $dotnet = Join-Path $repoRoot ".dotnet\dotnet.exe"
    }
    elseif (Test-Path "C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\ThirdParty\DotNet\10.0\win-x64\dotnet.exe") {
        $dotnet = "C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\ThirdParty\DotNet\10.0\win-x64\dotnet.exe"
        $env:DOTNET_ROOT = "C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\ThirdParty\DotNet\10.0\win-x64"
    }
    else {
        $dotnet = "dotnet"
    }

    $isccCandidates = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    )
    $iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) {
        throw "Inno Setup 6 (ISCC.exe) não encontrado."
    }

    Write-Output "=== 1. Compilar solucao em Release ($Version) ==="
    & $dotnet build "CS2Servers.sln" -c Release -warnaserror -p:Version=$Version -p:AssemblyVersion=$NumericVersion -p:FileVersion=$NumericVersion -p:InformationalVersion=$Version -p:PathMap="$repoRoot=."
    if ($LASTEXITCODE -ne 0) { throw "Falha na compilação Release." }

    if (-not $SkipTests) {
        Write-Output "=== 2. Executar suite completa de testes ==="
        & $dotnet test "CS2Servers.sln" -c Release --no-build --no-restore --blame-hang-timeout 60s
        if ($LASTEXITCODE -ne 0) { throw "Falha nos testes automatizados." }
    }

    Write-Output "=== 3. Publicar suite autonoma (Desktop + Worker + Updater) sem PDB ==="
    if ([string]::IsNullOrWhiteSpace($PublishSubDir)) {
        $PublishSubDir = "artifacts\CS2Servers-v$Version-win-x64"
    }
    $publishDir = if ([System.IO.Path]::IsPathRooted($PublishSubDir)) { $PublishSubDir } else { Join-Path $repoRoot $PublishSubDir }
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    foreach ($proj in @(
        "src\CS2Servers.Desktop\CS2Servers.Desktop.csproj",
        "src\CS2Servers.Worker\CS2Servers.Worker.csproj",
        "src\CS2Servers.Updater\CS2Servers.Updater.csproj"
    )) {
        & $dotnet publish $proj -c Release -r win-x64 --self-contained true -warnaserror -p:UiPreview=false -p:PublishSingleFile=true -p:Version=$Version -p:AssemblyVersion=$NumericVersion -p:FileVersion=$NumericVersion -p:InformationalVersion=$Version -p:DebugType=none -p:DebugSymbols=false -p:PathMap="$repoRoot=." -o $publishDir
        if ($LASTEXITCODE -ne 0) { throw "Falha na publicação autónoma de $proj." }
    }

    Write-Output "=== 3b. Verificar paridade de versoes e gerar manifesto de instalacao V2 ==="
    $requiredExes = @("CS2Servers.Desktop.exe", "CS2Servers.Worker.exe", "CS2Servers.Updater.exe")
    foreach ($exeName in $requiredExes) {
        $fullExe = Join-Path $publishDir $exeName
        if (-not (Test-Path $fullExe)) { throw "Executável obrigatório ausente na publicação: $exeName" }
        $fv = (Get-Item $fullExe).VersionInfo.FileVersion
        if ($fv -ne $NumericVersion) { throw "Versão incompatível em ${exeName}: obtido '$fv', esperado '$NumericVersion'." }
    }
    $installManifest = [ordered]@{
        product = "CS2 Servers V2"
        appId = "{9E5C7A1B-4D82-4F6E-B319-7A2F5C8E4D02}"
        version = $Version
        numericVersion = $NumericVersion
        requiredExecutables = $requiredExes
        generatedAtUtc = [DateTimeOffset]::UtcNow.ToString("O")
    }
    $manifestPath = Join-Path $publishDir ".cs2servers-v2-install.json"
    [System.IO.File]::WriteAllText($manifestPath, ($installManifest | ConvertTo-Json -Depth 4), [System.Text.UTF8Encoding]::new($false))

    $pubFiles = Get-ChildItem $publishDir -Recurse -File
    $pdbCount = @($pubFiles | Where-Object { $_.Extension -eq ".pdb" }).Count
    if ($pdbCount -ne 0) { throw "Encontrados $pdbCount ficheiros PDB na publicação." }
    $pathLeaks = @(Select-String -Path ($pubFiles | ForEach-Object { $_.FullName }) -Pattern "EmersonPc" -ErrorAction SilentlyContinue).Count
    if ($pathLeaks -ne 0) { throw "Encontrados caminhos locais de desenvolvimento na publicação." }

    $releaseDir = Join-Path $repoRoot "artifacts\releases\v$Version"
    New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null

    Write-Output "=== 4. Gerar instalador Windows (Inno Setup 6) ==="
    $issPath = Join-Path $repoRoot "installer\CS2ServersV2.iss"
    & $iscc "/DMyAppVersion=$Version" "/DAppNumericVersion=$NumericVersion" "/DSourceDir=$publishDir" "/DOutputDir=$releaseDir" $issPath
    if ($LASTEXITCODE -ne 0) { throw "Falha ao compilar instalador Inno Setup." }

    $setupName = "CS2Servers-v$Version-win-x64-setup.exe"
    $setupPath = Join-Path $releaseDir $setupName
    $exePath = Join-Path $publishDir "CS2Servers.Desktop.exe"
    $checksumItems = @(@{ Path = $setupPath; Label = $setupName })

    if ($IncludePortableZip) {
        Write-Output "=== Gerar pacote portatil ZIP ==="
        $zipName = "CS2Servers-v$Version-win-x64-portable.zip"
        $zipPath = Join-Path $releaseDir $zipName
        if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::CreateFromDirectory($publishDir, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $false)
        $checksumItems += @(
            @{ Path = $zipPath; Label = $zipName },
            @{ Path = $exePath; Label = "CS2Servers.Desktop.exe" },
            @{ Path = (Join-Path $publishDir "CS2Servers.Worker.exe"); Label = "CS2Servers.Worker.exe" },
            @{ Path = (Join-Path $publishDir "CS2Servers.Updater.exe"); Label = "CS2Servers.Updater.exe" }
        )
    }

    Write-Output "=== 5. Gerar SHA256SUMS.txt ==="
    $sumsLines = @()
    foreach ($item in $checksumItems) {
        $hash = (Get-FileHash $item.Path -Algorithm SHA256).Hash.ToLowerInvariant()
        $sumsLines += "$hash  $($item.Label)"
    }
    [System.IO.File]::WriteAllLines((Join-Path $releaseDir "SHA256SUMS.txt"), $sumsLines, [System.Text.UTF8Encoding]::new($false))

    Write-Output ("RELEASE_READY: Dir={0} SetupBytes={1} ExeBytes={2}" -f $releaseDir, (Get-Item $setupPath).Length, (Get-Item $exePath).Length)
}
finally {
    Pop-Location
}
