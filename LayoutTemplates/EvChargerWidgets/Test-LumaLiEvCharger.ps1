
# LumaLi EV charger simulation (VW ID. Buzz on an 11 kW AC wallbox)
# Runs one full session over $DurationMinutes and streams it to LumaLi over the "LumaLi.Sensors" pipe:
#   Available -> Connected -> Charging (ramp, plateau, taper) -> Finishing -> Available (unplugged)
# The charge is simulated in "car time" and compressed into the real duration you choose.
# Keep this file ASCII-only: Windows PowerShell 5.1 reads BOM-less files as ANSI.

# ---------------- Settings ----------------
$DurationMinutes = 5        # real minutes the whole session runs
$TickSeconds     = 1        # seconds between updates
$SimulateFault   = $false   # $true = the charger drops into Fault for a short while mid-charge
$ChargeMode      = "Fast"   # Fast, Eco or Scheduled (text sensor only)

$VehicleName  = "VW Skoda. Buzz"
$BatteryKWh   = 77          # usable battery of the ID. Buzz Pro
$StartSoc     = 20          # % when the car is plugged in
$TargetSoc    = 90          # % where the charger stops
$MaxPowerKw   = 11          # 3-phase AC wallbox
$GridVoltage  = 230         # volts per phase
$KmPerKWh     = 4.5         # real-world range added per kWh
$PricePerKWh  = 2.5         # kr per kWh
$AmbientTemp  = 15          # degrees C

# Share of the total time spent in each phase (must add up to 1)
$AvailableShare  = 0.05
$ConnectedShare  = 0.05
$ChargingShare   = 0.75
$FinishingShare  = 0.075
# the rest is the unplugged "Available" tail

$PipeName = "LumaLi.Sensors"
$Degree   = [string][char]0xB0
# -------------------------------------------

function Get-ChargePower([double]$soc, [double]$chargeSimSeconds) {
    # soft start over the first 5 simulated minutes, then a taper above 80 %
    $ramp  = [math]::Min(1.0, 0.15 + ($chargeSimSeconds / 300.0) * 0.85)
    $taper = 1.0
    if ($soc -gt 80) { $taper = [math]::Max(0.2, 1.0 - 0.06 * ($soc - 80)) }
    return $MaxPowerKw * $ramp * $taper
}

# Dry run: how many simulated seconds does a real charge take? Used to compress it into the chosen duration.
$dry = [double]$StartSoc
$drySeconds = 0.0
while ($dry -lt $TargetSoc -and $drySeconds -lt 86400) {
    $dryPower = Get-ChargePower $dry $drySeconds
    $dry += $dryPower * 10 / 3600 / $BatteryKWh * 100
    $drySeconds += 10
}

$totalSeconds   = $DurationMinutes * 60.0
$chargeRealSecs = $totalSeconds * $ChargingShare
$timeScale      = $drySeconds / $chargeRealSecs * 1.05   # small margin so the target is reached before the phase ends

$tConnected = $AvailableShare
$tCharging  = $tConnected + $ConnectedShare
$tFinishing = $tCharging + $ChargingShare
$tUnplugged = $tFinishing + $FinishingShare

# ---------------- Pipe handling ----------------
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

# ---------------- Simulation ----------------
Write-Host "LumaLi EV charger simulation - $VehicleName" -ForegroundColor Cyan
Write-Host ("Session: {0} min real time, about {1:N1} h of car time ({2:N0}x). Ctrl+C to stop." -f $DurationMinutes, ($drySeconds / 3600), $timeScale) -ForegroundColor Yellow

$soc          = [double]$StartSoc
$energy       = 0.0
$chargeSim    = 0.0
$connectorTemp = [double]$AmbientTemp
$power        = 0.0
$wasConnected = $false

$clock = [System.Diagnostics.Stopwatch]::StartNew()
$last  = 0.0
$connectedOnce = $false

try {
    while ($true) {
        $e = $clock.Elapsed.TotalSeconds
        $dt = $e - $last
        $last = $e
        $f = [math]::Min(1.0, $e / $totalSeconds)

        $status = "Available"
        if ($f -ge $tUnplugged) { $status = "Available" }
        elseif ($f -ge $tFinishing) { $status = "Finishing" }
        elseif ($f -ge $tCharging) { $status = "Charging" }
        elseif ($f -ge $tConnected) { $status = "Connected" }

        $faultNow = $SimulateFault -and $status -eq "Charging" -and $f -ge ($tCharging + $ChargingShare * 0.45) -and $f -lt ($tCharging + $ChargingShare * 0.55)
        if ($faultNow) { $status = "Fault" }

        $power = 0.0
        if ($status -eq "Charging") {
            if ($soc -ge $TargetSoc) {
                $status = "Finishing"
            }
            else {
                $power = Get-ChargePower $soc $chargeSim
                $simDt = $dt * $timeScale
                $chargeSim += $simDt
                $energy += $power * $simDt / 3600
                $soc += $power * $simDt / 3600 / $BatteryKWh * 100
                if ($soc -gt $TargetSoc) { $soc = [double]$TargetSoc }
            }
        }

        # unplugged: the session counters reset
        if ($status -eq "Available" -and $f -ge $tUnplugged) {
            $energy = 0.0
            $chargeSim = 0.0
        }

        $noise = (Get-Random -Minimum -30 -Maximum 31) / 10.0
        $voltage = $GridVoltage + $noise
        $current = 0.0
        if ($power -gt 0) { $current = $power * 1000 / (3 * $voltage) }

        $tempTarget = $AmbientTemp + $power * 2.0
        $connectorTemp += ($tempTarget - $connectorTemp) * (1 - [math]::Exp(-$dt / 20.0))

        $minutesLeft = 0.0
        if ($power -gt 0) {
            $remainingKWh = ($TargetSoc - $soc) / 100 * $BatteryKWh
            $minutesLeft = [math]::Min(600.0, $remainingKWh / [math]::Max(1.0, $power) * 60)
        }

        $message = [ordered]@{
            sensors = @(
                (New-Num "external.ev.power"    "Charging Power" "kW"  0   22  ([math]::Round($power, 2))),
                (New-Num "external.ev.soc"      "Battery Level"  "%"   0   100 ([math]::Round($soc, 1))),
                (New-Num "external.ev.current"  "Charging Current" "A" 0   32  ([math]::Round($current, 1))),
                (New-Num "external.ev.voltage"  "Grid Voltage"   "V"   200 260 ([math]::Round($voltage, 1))),
                (New-Num "external.ev.energy"   "Session Energy" "kWh" 0   100 ([math]::Round($energy, 2))),
                (New-Num "external.ev.range"    "Range Added"    "km"  0   600 ([math]::Round($energy * $KmPerKWh, 0))),
                (New-Num "external.ev.temp"     "Connector Temp" ($Degree + "C") 0 80 ([math]::Round($connectorTemp, 1))),
                (New-Num "external.ev.timeleft" "Time Remaining" "min" 0   600 ([math]::Round($minutesLeft, 0))),
                (New-Num "external.ev.cost"     "Session Cost"   "kr"  0   200 ([math]::Round($energy * $PricePerKWh, 2))),
                (New-Text "external.ev.status"  "Charger Status" $status),
                (New-Text "external.ev.mode"    "Charge Mode"    $ChargeMode),
                (New-Text "external.ev.vehicle" "Vehicle"        $VehicleName)
            )
        } | ConvertTo-Json -Depth 5 -Compress

        $sent = Send-Message $message
        $link = "sent"
        if (-not $sent) { $link = "NO PIPE" }

        $color = "Green"
        if (-not $sent) { $color = "Red" }
        elseif ($status -eq "Fault") { $color = "Magenta" }
        Write-Host ("[{0,5:N0}s] {1,-9} {2,5:N1} kW  {3,5:N1} %  {4,6:N2} kWh  {5,3:N0} min left  {6,5:N1} {7}C  ({8})" -f $e, $status, $power, $soc, $energy, $minutesLeft, $connectorTemp, $Degree, $link) -ForegroundColor $color

        if ($e -ge $totalSeconds) { break }

        $sleepMs = [int]($TickSeconds * 1000 - ($clock.Elapsed.TotalSeconds - $e) * 1000)
        if ($sleepMs -gt 0) { Start-Sleep -Milliseconds $sleepMs }
    }
}
finally {
    Close-Pipe
}

Write-Host "Session finished." -ForegroundColor Cyan
