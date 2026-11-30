#!/usr/bin/env python3
# <xbar.title>Memory (JSON)</xbar.title>
# <xbar.version>v1.0</xbar.version>
# <xbar.author>TrayWisp contributors</xbar.author>
# <xbar.desc>Shows how much physical memory is in use, with an icon and a progress indicator. Example plugin.</xbar.desc>
# <xbar.dependencies>python3</xbar.dependencies>
#
# The same measurement as memory.1m.py, printed with the JSON output protocol.
# The file name sets a one-minute refresh interval: memory-json.1m.py.

import ctypes
import json


class MemoryStatus(ctypes.Structure):
    _fields_ = [
        ("length", ctypes.c_uint32),
        ("load", ctypes.c_uint32),
        ("total", ctypes.c_uint64),
        ("available", ctypes.c_uint64),
        ("total_commit", ctypes.c_uint64),
        ("available_commit", ctypes.c_uint64),
        ("total_virtual", ctypes.c_uint64),
        ("available_virtual", ctypes.c_uint64),
        ("available_extended", ctypes.c_uint64),
    ]


status = MemoryStatus()
status.length = ctypes.sizeof(status)
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
if not kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
    raise ctypes.WinError(ctypes.get_last_error())

gibibyte = 1024 ** 3
output = {
    "titles": [
        {"text": f"RAM {status.load}%", "visual": {"icon": "memory", "progress": min(status.load, 100)}}
    ],
    "items": [
        {"type": "item", "text": f"In use: {(status.total - status.available) / gibibyte:.1f} GiB"},
        {"type": "item", "text": f"Total: {status.total / gibibyte:.1f} GiB"},
    ],
}

print("TRAYWISP-JSON/1")
print(json.dumps(output))
