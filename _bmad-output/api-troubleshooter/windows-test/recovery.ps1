# Lost database connection test for API self-recovery (story 1.1). Reads only; test company only.
# Default: restart the Firebird service. -KillConnection: end only the Firebird process of our own connection
# (Firebird in Classic mode has one process per connection); the main Firebird process keeps running.
# -ApiStyle: log in again with Login(user, password), as the API does. The first login always names the test company.
param(
  [Parameter(Mandatory)][string]$Dcf,
  [Parameter(Mandatory)][string]$Fdb,
  [Parameter(Mandatory)][string]$FirebirdService,
  [switch]$ApiStyle,
  [switch]$KillConnection
)
$ErrorActionPreference = 'Stop'

function Log($m) { '{0} {1}' -f (Get-Date -Format 'HH:mm:ss'), $m }
function SqlaccPids { @(Get-Process SQLACC -ErrorAction SilentlyContinue | ForEach-Object { $_.Id }) }
function Tcp {
  $p = SqlaccPids
  @(Get-NetTCPConnection -RemotePort 3050 -State Established -ErrorAction SilentlyContinue | Where-Object { $p -contains $_.OwningProcess }).Count
}
function FirebirdPid {
  $s = Get-CimInstance Win32_Service | Where-Object { $_.Name -eq $FirebirdService }
  if (-not $s) { throw 'Khong thay service Firebird.' }
  [int]$s.ProcessId
}
# Classic mode: the children of the main firebird.exe, one per connection.
function Workers([int]$main) {
  @(Get-CimInstance Win32_Process -Filter "Name='firebird.exe' AND ParentProcessId=$main" | ForEach-Object { [int]$_.ProcessId })
}
function Err($e) {
  $x = $e.Exception
  while ($x.InnerException) { $x = $x.InnerException }
  '{0} 0x{1:X8} {2}' -f $x.GetType().Name, $x.HResult, $x.Message
}
function Release($o) { if ($null -ne $o) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($o) } }
function Collect { [GC]::Collect(); [GC]::WaitForPendingFinalizers() }
function Probe($a, $label) {
  try { $l = $a.IsLogin } catch { $l = 'LOI ' + (Err $_) }
  $script:ok = $false
  try {
    $d = $a.DBManager.NewDataSet('SELECT 1 AS N FROM RDB$DATABASE')
    $d.First()
    Release $d
    $q = 'OK'; $script:ok = $true
  } catch { $q = 'LOI ' + (Err $_) }
  Log "$label | IsLogin=$l | query=$q | pid=$((SqlaccPids) -join ',') | tcp3050=$(Tcp)"
}
# Database the session is really in. Kept in memory; only 'giong' / 'KHAC' / 'khong doc duoc' is printed.
function CompanyId($a) {
  try {
    $d = $a.DBManager.NewDataSet('SELECT MON$DATABASE_NAME AS DBNAME FROM MON$DATABASE')
    $d.First()
    $v = [string]$d.FindField('DBNAME').AsString
    Release $d
    if ($v) { $v } else { $null }
  } catch { Log "CompanyId: LOI $((Err $_) -replace '[A-Za-z]:\\\S+', '<duong dan>')" | Out-Host; $null }
}
function SameCompany($a) {
  $now = CompanyId $a
  $script:same = ($null -ne $company) -and ($now -eq $company)
  $t = if ($null -eq $now -or $null -eq $company) { 'khong doc duoc' } elseif ($same) { 'giong' } else { 'KHAC' }
  Log "Cong ty sau khi noi lai: $t"
}
function Login($a, [bool]$short) {
  $kind = if ($short) { '2 tham so' } else { '4 tham so' }
  try {
    if ($short) { [void]$a.Login($user, $pass) } else { [void]$a.Login($user, $pass, $Dcf, $Fdb) }
    Log "Login ($kind): OK"
  } catch { Log "Login ($kind): LOI $(Err $_)" }
}
# Query works but no TCP to the server: this may be the embedded, real company. Never go on.
function OnServer { (Tcp) -gt 0 }

if (SqlaccPids) { throw 'SQLACC dang chay. Dung lai.' }
if (Get-Process SqlAccountRestAPI -ErrorAction SilentlyContinue) { throw 'API dang chay. Dung lai.' }
$before = FirebirdPid
if ($before -eq 0) { throw 'Service Firebird chua chay.' }
if ($KillConnection) {
  if ((Get-Process -Id $before).ProcessName -ne 'firebird') { throw 'Service nay khong chay firebird.exe truc tiep (co the la Guardian). Dung lai.' }
  if (@(Workers $before).Count -gt 0) { throw 'Dang co ket noi khac toi Firebird. Dung lai.' }
}

$user = Read-Host 'User cong ty THU'
$sec = Read-Host 'Mat khau cong ty THU' -AsSecureString
$pass = [System.Net.NetworkCredential]::new('', $sec).Password
$app = $null
$company = $null
$same = $false
$result = 'CHUA XONG'
try {
  $start = Get-Date
  $app = New-Object -ComObject SQLAcc.BizApp
  Login $app $false
  Probe $app '1 truoc'
  if (-not $ok) { $result = 'DUNG: khong truy van duoc cong ty thu'; return }
  if (-not (OnServer)) { $result = 'DUNG: tcp3050=0, khong phai Firebird server'; return }
  $company = CompanyId $app
  Log "Doc duoc ten database: $($null -ne $company)"

  if ($KillConnection) {
    $w = @(Workers $before)
    if ($w.Count -eq 0) { $result = 'DUNG: khong thay tien trinh rieng cua ket noi, Firebird khong o che do Classic'; return }
    Stop-Process -Id $w -Force
    Start-Sleep 2
    if ((FirebirdPid) -ne $before) { $result = 'DUNG: Firebird chinh cung bi khoi dong lai'; return }
    Log "2 Da tat tien trinh cua ket noi | pid $($w -join ',') | Firebird chinh van la $before"
  } else {
    Restart-Service $FirebirdService
    $after = FirebirdPid
    if ($after -eq 0 -or $after -eq $before) { $result = 'DUNG: PID Firebird khong doi'; return }
    Log "2 Firebird da khoi dong lai | pid $before -> $after"
  }

  foreach ($i in 1..4) { Probe $app "3.$i phien cu"; Start-Sleep 15 }
  if ($ok) {
    $result = if (OnServer) { 'PHIEN CU TU HOI PHUC' } else { 'DUNG: truy van OK nhung tcp3050=0' }
    return
  }

  Log '4 MUC 1: tao lai COM'
  Release $app; $app = $null; Collect; Start-Sleep 3
  Log "sau khi nha COM | pid=$((SqlaccPids) -join ',')"
  $app = New-Object -ComObject SQLAcc.BizApp
  Probe $app '4a chua Login'
  if (-not $ok) { Login $app $ApiStyle.IsPresent; Probe $app '4b sau Login' }
  if ($ok) { SameCompany $app; $result = if ($company -and -not $same) { 'DUNG: sau muc 1 vao cong ty KHAC hoac khong xac nhan duoc cong ty' } elseif (OnServer) { 'MUC 1 DU' } else { 'DUNG: sau muc 1 tcp3050=0, co the vao nham cong ty' }; return }

  Log '5 MUC 2: dong SQLACC do script nay mo'
  $app = $null; Collect
  Get-Process SQLACC -ErrorAction SilentlyContinue | Where-Object { $_.StartTime -gt $start } | Stop-Process -Force
  Start-Sleep 5
  $app = New-Object -ComObject SQLAcc.BizApp
  Login $app $ApiStyle.IsPresent
  Probe $app '5 sau khi dong'
  if ($ok) { SameCompany $app }
  $result = if (-not $ok) { 'MUC 2 KHONG DU' } elseif ($company -and -not $same) { 'DUNG: sau muc 2 vao cong ty KHAC hoac khong xac nhan duoc cong ty' } elseif (OnServer) { 'CAN MUC 2' } else { 'DUNG: sau muc 2 tcp3050=0, co the vao nham cong ty' }
}
finally {
  $pass = $null
  try { Release $app } catch { }
  $app = $null; Collect
  Log "KET QUA: $result | Firebird pid=$(FirebirdPid) | SQLACC pid=$((SqlaccPids) -join ',')"
}
