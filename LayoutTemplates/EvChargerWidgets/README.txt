EV Charger (Widgets) - importable LumaLi layout
===============================================

Files
  EV Charger (Widgets).json   the layout
  vehicle.png                 the vehicle picture (transparent PNG, about 1.63:1)
  Test-LumaLiEvCharger.ps1    example script that simulates a charging session

Use it
  1. In LumaLi open Templates > Import layout... and choose the .json file.
  2. Select the van picture in the editor and pick vehicle.png (or your own car).
     Use a PNG or JPG. WebP is not supported. Crop close to the car and keep the
     same shape (about 1.63:1) or the picture is cropped to fill its box.
  3. Run the script (or your own) so values flow in.

Build your own automation
  LumaLi listens on the named pipe "LumaLi.Sensors". Send one JSON line per update:
    {"sensors":[ {...}, {...} ]}
  Numeric sensor:  {"id":"external.ev.soc","name":"Battery Level","unit":"%","min":0,"max":100,"value":54.2}
  Text sensor:     {"id":"external.ev.status","name":"Charger Status","value":"Charging"}
  Ids must start with "external.". Units shown on the screen come from "unit".

Sensor ids this layout reads
  external.ev.power      kW    0-22     charging power
  external.ev.soc        %     0-100    battery level
  external.ev.current    A     0-32
  external.ev.voltage    V     200-260
  external.ev.energy     kWh   0-100    energy added this session
  external.ev.range      km    0-600    range added
  external.ev.temp       C     0-80     connector temperature (amber at 55, red at 70)
  external.ev.timeleft   min   0-600
  external.ev.cost       kr    0-200
  external.ev.status     text  Available / Connected / Charging / Finishing / Fault
  external.ev.mode       text  Fast / Eco / Scheduled
  external.ev.vehicle    text  vehicle name

Tip: to show a different unit than the script sends, type it into the widget's Text field.
