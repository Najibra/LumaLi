
# LumaLi sensor pipe demo - the simplest possible example of feeding LumaLi from a script.
#
# HOW IT WORKS
#   1. LumaLi listens on the Windows named pipe  \\.\pipe\LumaLi.Sensors
#   2. Any program can connect and write ONE LINE of JSON per update:
#        {"sensors":[ {"id":"external.demo.temp","name":"Temperature","unit":"C","min":0,"max":100,"value":42.5},
#                     {"id":"external.demo.status","name":"Status","value":"OK"} ]}
#   3. A sensor with min/max/unit is numeric (use it on Value, Gauge, Ring, Bar, Graph widgets).
#      A sensor with only id/name/value is text (use it in Text widgets as {external.demo.status}).
#   4. Ids must start with "external.". Send the values again whenever they change.
#
# This script sends random, smoothly moving values twice a second. Stop it with Ctrl+C.
# Keep this file ASCII-only: Windows PowerShell 5.1 reads BOM-less files as ANSI.

# ---------------- Settings ----------------
$TickSeconds = 0.5              # seconds between updates
$Modes       = @("Eco", "Balanced", "Turbo")   # the text sensor picks one of these now and then
$PipeName    = "LumaLi.Sensors"
$Degree      = [string][char]0xB0
# -------------------------------------------

$script:pipe   = $null
$script:writer = $null

function Connect-Pipe {
    try {
        $p = New-Object System.IO.Pipes.NamedPipeClientStream(".", $PipeName, [System.IO.Pipes.PipeDirection]::Out)
        $p.Connect(1000)
        $w = New-Object System.IO.StreamWriter($p)   # UTF-8, as LumaLi expects
        $w.AutoFlush = $true
        $script:pipe = $p
        $script:writer = $w
        return $true
    }
    catch {
        if ($p) { $p.Dispose() }
        return $false
    }
}

function Close-Pipe {
    if ($script:writer) { try { $script:writer.Dispose() } catch {} }
    if ($script:pipe)   { try { $script:pipe.Dispose() }   catch {} }
    $script:writer = $null
    $script:pipe = $null
}

# Sends one line of JSON, (re)connecting when LumaLi was not running or was restarted.
function Send-Message([string]$json) {
    if (-not $script:pipe -or -not $script:pipe.IsConnected) {
        Close-Pipe
        if (-not (Connect-Pipe)) { return $false }
    }
    try {
        $script:writer.WriteLine($json)
        return $true
    }
    catch {
        Close-Pipe
        return $false
    }
}

function New-Num($id, $name, $unit, $min, $max, $value) {
    return [ordered]@{ id = $id; name = $name; unit = $unit; min = $min; max = $max; value = $value }
}

function New-Text($id, $name, $value) {
    return [ordered]@{ id = $id; name = $name; value = $value }
}

# Moves $value a little towards a random target so the numbers drift instead of jumping.
function Step([double]$value, [double]$min, [double]$max, [double]$speed) {
    $v = $value + ((Get-Random -Minimum -100 -Maximum 101) / 100.0) * $speed * ($max - $min)
    return [math]::Max($min, [math]::Min($max, $v))
}

Write-Host "LumaLi sensor pipe demo - sending random values. Ctrl+C to stop." -ForegroundColor Cyan

$temp  = 45.0
$load  = 35.0
$rpm   = 1500.0
$power = 120.0
$level = 70.0
$mode  = $Modes[0]
$tick  = 0
$clock = [System.Diagnostics.Stopwatch]::StartNew()

try {
    while ($true) {
        $tick++
        $temp  = Step $temp  25 90 0.03
        $load  = Step $load  0  100 0.06
        $rpm   = Step $rpm   500 3000 0.05
        $power = Step $power 0  300 0.05
        $level = Step $level 0  100 0.02
        $wave  = 50 + 40 * [math]::Sin($clock.Elapsed.TotalSeconds / 3.0) + (Get-Random -Minimum -5 -Maximum 6)
        if ($tick % 20 -eq 0) { $mode = $Modes | Get-Random }

        $message = [ordered]@{
            sensors = @(
                (New-Num  "external.demo.temp"  "Temperature" ($Degree + "C") 0 100  ([math]::Round($temp, 1))),
                (New-Num  "external.demo.load"  "Load"        "%"   0 100   ([math]::Round($load, 0))),
                (New-Num  "external.demo.rpm"   "Speed"       "rpm" 0 3000  ([math]::Round($rpm, 0))),
                (New-Num  "external.demo.power" "Power"       "W"   0 300   ([math]::Round($power, 0))),
                (New-Num  "external.demo.level" "Level"       "%"   0 100   ([math]::Round($level, 0))),
                (New-Num  "external.demo.wave"  "Wave"        ""    0 100   ([math]::Round($wave, 1))),
                (New-Text "external.demo.mode"  "Mode"        $mode),
                (New-Text "external.demo.clock" "Clock"       (Get-Date -Format "HH:mm:ss")),
                (New-Text "external.demo.status" "Script status" "Sending")
            )
        } | ConvertTo-Json -Depth 5 -Compress

        $sent = Send-Message $message
        $color = "Green"
        $link = "sent"
        if (-not $sent) { $color = "Red"; $link = "NO PIPE - is LumaLi running?" }
        Write-Host ("#{0,4}  temp {1,5:N1} {2}C  load {3,3:N0} %  rpm {4,4:N0}  power {5,3:N0} W  level {6,3:N0} %  mode {7,-8} ({8})" -f $tick, $temp, $Degree, $load, $rpm, $power, $level, $mode, $link) -ForegroundColor $color

        Start-Sleep -Milliseconds ([int]($TickSeconds * 1000))
    }
}
finally {
    Close-Pipe
}
