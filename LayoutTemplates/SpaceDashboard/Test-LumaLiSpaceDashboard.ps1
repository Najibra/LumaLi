
# LumaLi space dashboard: live ISS position plus NASA near-Earth asteroids
# Pulls data from open APIs and streams it to LumaLi over the "LumaLi.Sensors" named pipe.
#   ISS position / speed / altitude   https://api.wheretheiss.at       (no key, polled every few seconds)
#   People currently in space         http://api.open-notify.org       (no key)
#   Near-Earth asteroids today        https://api.nasa.gov (NeoWs)     (DEMO_KEY works, but is rate limited)
# If an API is unreachable the last known values are kept and the script retries.
# Keep this file ASCII-only: Windows PowerShell 5.1 reads BOM-less files as ANSI.

# ---------------- Settings ----------------
$NasaApiKey      = "DEMO_KEY"   # get your own free key at https://api.nasa.gov for higher limits
$IssPollSeconds  = 5            # how often the ISS is polled (and values re-sent to LumaLi)
$NeoPollMinutes  = 30           # how often the NASA asteroid feed is polled (DEMO_KEY allows about 30 requests per hour)
$RunMinutes      = 0            # 0 = run until Ctrl+C

$PipeName = "LumaLi.Sensors"
$Degree   = [string][char]0xB0
# -------------------------------------------

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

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

# ---------------- Data sources ----------------
# Latest values; these are re-sent every tick so LumaLi always has a complete set.
$iss = @{ lat = 0.0; lon = 0.0; alt = 0.0; speed = 0.0; visibility = "Unknown"; ok = $false }
$crew = @{ count = 0; rows = @(" ", " ", " "); ok = $false }
$neo = @{ count = 0; hazard = 0; closest = 0.0; largest = 0.0; fastest = 0.0; nextName = "-"; ok = $false }

function Update-Iss {
    try {
        $r = Invoke-RestMethod -Uri "https://api.wheretheiss.at/v1/satellites/25544" -TimeoutSec 10
        $iss.lat = [double]$r.latitude
        $iss.lon = [double]$r.longitude
        $iss.alt = [double]$r.altitude
        $iss.speed = [double]$r.velocity
        $v = [string]$r.visibility
        if ($v.Length -gt 0) { $iss.visibility = (Get-Culture).TextInfo.ToTitleCase($v) }
        $iss.ok = $true
    }
    catch { $iss.ok = $false }
}

function Update-Crew {
    try {
        $r = Invoke-RestMethod -Uri "http://api.open-notify.org/astros.json" -TimeoutSec 10
        $names = @($r.people | ForEach-Object { $_.name })
        $crew.count = [int]$r.number
        # the screen does not wrap text, so the names are sent as rows of four
        for ($i = 0; $i -lt 3; $i++) {
            $chunk = @($names | Select-Object -Skip ($i * 4) -First 4)
            $crew.rows[$i] = if ($chunk.Count -gt 0) { $chunk -join ", " } else { " " }
        }
        $crew.ok = $true
    }
    catch { $crew.ok = $false }
}

function Update-Neo {
    try {
        $uri = "https://api.nasa.gov/neo/rest/v1/feed/today?api_key=$NasaApiKey"
        $r = Invoke-RestMethod -Uri $uri -TimeoutSec 20
        $objects = @()
        foreach ($day in $r.near_earth_objects.PSObject.Properties) { $objects += @($day.Value) }
        if ($objects.Count -gt 0) {
            $rows = $objects | ForEach-Object {
                $ca = $_.close_approach_data[0]
                [pscustomobject]@{
                    Name    = [string]$_.name
                    Hazard  = [bool]$_.is_potentially_hazardous_asteroid
                    Size    = [double]$_.estimated_diameter.meters.estimated_diameter_max
                    MissMkm = [double]$ca.miss_distance.kilometers / 1000000.0
                    Speed   = [double]$ca.relative_velocity.kilometers_per_hour
                }
            }
            $nearest = $rows | Sort-Object MissMkm | Select-Object -First 1
            $neo.count = $rows.Count
            $neo.hazard = @($rows | Where-Object { $_.Hazard }).Count
            $neo.closest = $nearest.MissMkm
            $neo.largest = ($rows | Measure-Object Size -Maximum).Maximum
            $neo.fastest = ($rows | Measure-Object Speed -Maximum).Maximum
            $neo.nextName = $nearest.Name.Trim("() ")
        }
        else {
            $neo.count = 0; $neo.hazard = 0; $neo.closest = 0.0; $neo.largest = 0.0; $neo.fastest = 0.0; $neo.nextName = "-"
        }
        $neo.ok = $true
    }
    catch { $neo.ok = $false }
}

function Get-Sensors {
    $live = if ($iss.ok) { "Live" } else { "Reconnecting" }
    return @(
        (New-Num "external.space.iss.alt"   "ISS Altitude"  "km"   300 450   ([math]::Round($iss.alt, 1))),
        (New-Num "external.space.iss.speed" "ISS Speed"     "km/h" 0   30000 ([math]::Round($iss.speed, 0))),
        (New-Num "external.space.iss.lat"   "ISS Latitude"  $Degree (-52) 52 ([math]::Round($iss.lat, 2))),
        (New-Num "external.space.iss.lon"   "ISS Longitude" $Degree (-180) 180 ([math]::Round($iss.lon, 2))),
        (New-Text "external.space.iss.visibility" "ISS Visibility" $iss.visibility),
        (New-Num "external.space.crew.count" "People in Space" "" 0 20 $crew.count),
        (New-Text "external.space.crew.row1" "Crew Row 1" $crew.rows[0]),
        (New-Text "external.space.crew.row2" "Crew Row 2" $crew.rows[1]),
        (New-Text "external.space.crew.row3" "Crew Row 3" $crew.rows[2]),
        (New-Num "external.space.neo.count"   "Asteroids Today" "" 0 30 $neo.count),
        (New-Num "external.space.neo.hazard"  "Hazardous Asteroids" "" 0 10 $neo.hazard),
        (New-Num "external.space.neo.closest" "Closest Pass" "M km" 0 75 ([math]::Round($neo.closest, 2))),
        (New-Num "external.space.neo.largest" "Largest Asteroid" "m" 0 1500 ([math]::Round($neo.largest, 0))),
        (New-Num "external.space.neo.fastest" "Fastest Asteroid" "km/h" 0 100000 ([math]::Round($neo.fastest, 0))),
        (New-Text "external.space.neo.nextname" "Closest Asteroid" $neo.nextName),
        (New-Text "external.space.status" "Data Link" $live),
        (New-Text "external.space.updated" "Last Update" (Get-Date).ToString("HH:mm:ss"))
    )
}

# ---------------- Main loop ----------------
Write-Host "LumaLi space dashboard - ISS and NASA asteroid data" -ForegroundColor Cyan
Write-Host ("ISS every {0} s, asteroids every {1} min. Ctrl+C to stop." -f $IssPollSeconds, $NeoPollMinutes) -ForegroundColor Yellow

$clock = [System.Diagnostics.Stopwatch]::StartNew()
$nextNeo = 0.0
$nextCrew = 0.0
$wasConnected = $false

try {
    while ($true) {
        Update-Iss
        if ($clock.Elapsed.TotalSeconds -ge $nextCrew) {
            Update-Crew
            $nextCrew = $clock.Elapsed.TotalSeconds + 600
        }
        if ($clock.Elapsed.TotalSeconds -ge $nextNeo) {
            Update-Neo
            # retry sooner if the API failed or is rate limited
            $nextNeo = $clock.Elapsed.TotalSeconds + $(if ($neo.ok) { $NeoPollMinutes * 60 } else { 300 })
        }

        $payload = @{ sensors = @(Get-Sensors) } | ConvertTo-Json -Compress -Depth 5
        $sent = Send-Message $payload

        if ($sent -and -not $wasConnected) { Write-Host "Connected to LumaLi" -ForegroundColor Green }
        if (-not $sent -and $wasConnected) { Write-Host "LumaLi pipe lost, retrying..." -ForegroundColor Red }
        if (-not $sent -and -not $wasConnected) { Write-Host "Waiting for LumaLi pipe..." -ForegroundColor DarkGray }
        $wasConnected = $sent

        Write-Host ("{0}  ISS {1,6:N1} km  {2,6:N0} km/h  lat {3,6:N2}  lon {4,7:N2}  {5,-10} | crew {6} | NEO {7} ({8} hazardous)  iss={9} neo={10}" -f (Get-Date).ToString("HH:mm:ss"), $iss.alt, $iss.speed, $iss.lat, $iss.lon, $iss.visibility, $crew.count, $neo.count, $neo.hazard, $iss.ok, $neo.ok)

        if ($RunMinutes -gt 0 -and $clock.Elapsed.TotalMinutes -ge $RunMinutes) { break }
        Start-Sleep -Seconds $IssPollSeconds
    }
}
finally {
    Close-Pipe
}
