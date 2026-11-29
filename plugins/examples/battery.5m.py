#!/usr/bin/env python3
# <xbar.title>Battery</xbar.title>
# <xbar.version>v1.0</xbar.version>
# <xbar.author>TrayWisp contributors</xbar.author>
# <xbar.desc>Shows the battery charge, or that there is no battery. Example plugin.</xbar.desc>
# <xbar.dependencies>python3</xbar.dependencies>
#
# Asks Windows with GetSystemPowerStatus through ctypes (standard library only).
# A desktop computer usually has no battery; the plugin then says so.
# The file name sets a five-minute refresh interval: battery.5m.py.

import ctypes


class PowerStatus(ctypes.Structure):
    _fields_ = [
        ("ac_line", ctypes.c_uint8),
        ("battery_flag", ctypes.c_uint8),
        ("percent", ctypes.c_uint8),
        ("system_flag", ctypes.c_uint8),
        ("seconds_left", ctypes.c_uint32),
        ("seconds_full", ctypes.c_uint32),
    ]


NO_BATTERY = 128
UNKNOWN = 255

status = PowerStatus()
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
if not kernel32.GetSystemPowerStatus(ctypes.byref(status)):
    raise ctypes.WinError(ctypes.get_last_error())

source = {0: "On battery", 1: "Plugged in"}.get(status.ac_line, "Power source unknown")
if status.battery_flag == UNKNOWN or (status.percent == UNKNOWN and not status.battery_flag & NO_BATTERY):
    print("Battery ?")
elif status.battery_flag & NO_BATTERY:
    print("No battery")
else:
    print(f"Battery {status.percent}%")
print("---")
print(source)
