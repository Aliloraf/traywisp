#!/usr/bin/env python3
# <xbar.title>Battery (JSON)</xbar.title>
# <xbar.version>v1.0</xbar.version>
# <xbar.author>TrayWisp contributors</xbar.author>
# <xbar.desc>Shows the battery charge with an icon, or that there is no battery. Example plugin.</xbar.desc>
# <xbar.dependencies>python3</xbar.dependencies>
#
# The same measurement as battery.5m.py, printed with the JSON output protocol.
# The file name sets a five-minute refresh interval: battery-json.5m.py.

import ctypes
import json


class PowerStatus(ctypes.Structure):
    _fields_ = [
        ("ac_line", ctypes.c_uint8),
        ("battery_flag", ctypes.c_uint8),
        ("percent", ctypes.c_uint8),
        ("system_flag", ctypes.c_uint8),
        ("seconds_left", ctypes.c_uint32),
        ("seconds_full", ctypes.c_uint32),
    ]


CHARGING = 8
NO_BATTERY = 128
UNKNOWN = 255

status = PowerStatus()
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
if not kernel32.GetSystemPowerStatus(ctypes.byref(status)):
    raise ctypes.WinError(ctypes.get_last_error())

source = {0: "On battery", 1: "Plugged in"}.get(status.ac_line, "Power source unknown")
visual = {"icon": "battery"}
if status.battery_flag == UNKNOWN or (status.percent == UNKNOWN and not status.battery_flag & NO_BATTERY):
    text = "Battery ?"
elif status.battery_flag & NO_BATTERY:
    text = "No battery"
else:
    text = f"Battery {status.percent}%"
    visual = {
        "icon": "charging" if status.battery_flag & CHARGING else "battery",
        "progress": min(status.percent, 100),
    }

output = {
    "titles": [{"text": text, "visual": visual}],
    "items": [{"type": "item", "text": source}],
}

print("TRAYWISP-JSON/1")
print(json.dumps(output))
