LumaLi Sensor Pipe Demo
=======================
Start here. One example of every widget type, driven by random values that a PowerShell
script sends to LumaLi over a named pipe.

Files
  Sensor Pipe Demo.json     the layout (1920x480)
  Test-LumaLiDemo.ps1       sends random values twice a second
  logo.gif                  animated GIF for the Image widget (data packets flowing through the pipe)

Use it
  1. In LumaLi open Templates > Import layout... and choose "Sensor Pipe Demo.json".
  2. The layout refers to logo.gif by file name only. In the editor select the Image widget
     (right side) and pick logo.gif, or any picture of your own. Delete the orange hint texts.
  3. Run the script:  powershell -ExecutionPolicy Bypass -File .\Test-LumaLiDemo.ps1
     The numbers and graph start moving. Ctrl+C stops it; LumaLi keeps the last values.

How the pipe works
  LumaLi listens on  \\.\pipe\LumaLi.Sensors  (Windows named pipe).
  Write ONE LINE of JSON per update:

    {"sensors":[
      {"id":"external.demo.temp","name":"Temperature","unit":"C","min":0,"max":100,"value":42.5},
      {"id":"external.demo.mode","name":"Mode","value":"Eco"} ]}

  - Numeric sensor: id, name, unit (may be empty), min, max (min < max) and value.
    Use it on Value, Gauge, Ring, Bar and Graph widgets (pick it in the widget's sensor list).
    A Value widget with empty Text shows the unit for you.
  - Text sensor: id, name and value (max 1024 characters). Use it in a Text widget as
    {external.demo.mode}; several tokens can be mixed in one text.
  - Ids must start with "external.". A line may be at most 16,384 characters.
  - Text does not wrap, so use several short Text widgets for long messages.
  - Any language works: the script only opens the pipe and writes lines.

Sensors used here
  external.demo.temp    Temperature (C)   Value
  external.demo.power   Power (W)         Value
  external.demo.rpm     Speed (rpm)       Gauge
  external.demo.load    Load (%)          Ring
  external.demo.level   Level (%)         Bar
  external.demo.wave    Wave              Graph
  external.demo.mode    text              Text
  external.demo.clock   text              Text
  external.demo.status  text              Text
  (CoreBars shows your PC's own CPU cores and does not use the pipe.)

Make it your own
  Copy the script, change the ids and the random Step lines to read a real source (a file,
  a web API, a database, a serial port) and point the widgets at your new sensors.
  Test-LumaLiEvCharger.ps1 and Test-LumaLiSpaceDashboard.ps1 show more advanced examples.
