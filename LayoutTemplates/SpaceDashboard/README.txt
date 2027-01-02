Space Dashboard - importable LumaLi layout fed by open APIs
===========================================================

Files
  Space Dashboard.json            the layout (1920x480)
  starfield.png                   background (generated starfield with an Earth glow)
  iss.png                         photo of the ISS with soft edges (NASA, public domain)
  shooting-stars.json             Lottie animation of shooting stars (transparent, 30 s loop)
  Test-LumaLiSpaceDashboard.ps1   pulls the data from the APIs and pipes it into LumaLi

Use it
  1. In LumaLi open Templates > Import layout... and choose "Space Dashboard.json".
  2. The layout refers to starfield.png and iss.png by file name only. In the editor set
     the background image to starfield.png and the image widget in the middle to iss.png, and the full-screen image widget (first in
      the list) to shooting-stars.json.
  3. Run the script:  powershell -ExecutionPolicy Bypass -File .\Test-LumaLiSpaceDashboard.ps1
     Settings (NASA key, poll intervals) are at the top of the script.

Where the data comes from (all free, no account needed)
  https://api.wheretheiss.at/v1/satellites/25544   ISS position, altitude, speed, daylight/eclipse
  http://api.open-notify.org/astros.json           people currently in space
  https://api.nasa.gov/neo/rest/v1/feed/today      near-Earth asteroids today (NASA NeoWs)

  The NASA DEMO_KEY is shared and limited to about 30 requests per hour per IP, so the asteroid
  feed is polled every 30 minutes. For your own key (free, instant) see https://api.nasa.gov and
  set $NasaApiKey in the script.
  If an API is unreachable the script keeps the last values and retries; the screen shows
  "Data link: Reconnecting" while the ISS feed is down.

Sensor ids this layout reads
  external.space.iss.alt          km     300-450     ISS altitude
  external.space.iss.speed        km/h   0-30000     ISS speed
  external.space.iss.lat          deg    -52-52      latitude
  external.space.iss.lon          deg    -180-180    longitude
  external.space.iss.visibility   text   Daylight / Visible / Eclipsed
  external.space.crew.count       -      0-20        people in space
  external.space.crew.row1..3     text   crew names, four per row (the screen does not wrap text)
  external.space.neo.count        -      0-30        asteroids today
  external.space.neo.hazard       -      0-10        potentially hazardous ones
  external.space.neo.closest      M km   0-75        closest pass, million km
  external.space.neo.largest      m      0-1500      largest estimated diameter
  external.space.neo.fastest      km/h   0-100000    fastest relative speed
  external.space.neo.nextname     text   name of the closest asteroid
  external.space.status           text   Live / Reconnecting
  external.space.updated          text   time of the last update

Build your own
  Swap in any open API: fetch the JSON, pick the fields, and send them to the "LumaLi.Sensors" pipe
  as {"sensors":[{"id":"external.x.y","name":"...","unit":"...","min":0,"max":100,"value":1}]}.
  Text values use {"id":"external.x.y","name":"...","value":"..."} and show up in widgets as
  {external.x.y}. See the EV Charger folder's README for the full format.

Credits
  iss.png is derived from the NASA photograph "International Space Station after undocking of
  STS-132" (public domain, https://images.nasa.gov/details-s132e012208).
