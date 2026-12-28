# Downloads and installs the pinned Inno Setup compiler on a CI runner and exports ISCC.
# Spezi.iss uses Inno Setup 7 features (SetupArchitecture, WizardStyle "modern dark"),
# so Chocolatey (6.x) is not an option. jrsoftware.org/download.php now returns HTML;
# since March 2026 the installers live on GitHub releases. Pinned + SHA-256 checked.
$url = 'https://github.com/jrsoftware/issrc/releases/download/is-7_1_1/innosetup-7.1.1-x64.exe'
$sha = '8A5A6711C3766A6E5FB74F280BA0E3551E719CE94538D901FDBD1F8F9920B3F0'
$setup = Join-Path $env:RUNNER_TEMP 'innosetup-7.1.1-x64.exe'
Write-Host "== downloading $url"
Invoke-WebRequest -UseBasicParsing $url -OutFile $setup
$actual = (Get-FileHash $setup -Algorithm SHA256).Hash
if ($actual -ne $sha) { throw "Inno Setup download hash mismatch: $actual" }
Write-Host '== installing Inno Setup 7.1.1'
$p = Start-Process $setup -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-','/ALLUSERS' -Wait -PassThru
Write-Host "== Inno Setup installer exit code $($p.ExitCode)"
if ($p.ExitCode -ne 0) { throw "Inno Setup install failed ($($p.ExitCode))" }
$iscc = Get-ChildItem "${env:ProgramFiles}\Inno Setup 7\ISCC.exe","${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe","$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
if (!$iscc) { throw 'ISCC.exe not found after installing Inno Setup' }
Write-Host "== using $($iscc.FullName)"
"ISCC=$($iscc.FullName)" >> $env:GITHUB_ENV
