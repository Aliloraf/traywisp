#!/usr/bin/env python3
# <xbar.title>Memory</xbar.title>
# <xbar.version>v1.0</xbar.version>
# <xbar.author>TrayWisp contributors</xbar.author>
# <xbar.desc>Shows how much physical memory is in use. Example plugin.</xbar.desc>
# <xbar.dependencies>python3</xbar.dependencies>
#
# Asks Windows with GlobalMemoryStatusEx through ctypes (standard library only).
# The file name sets a one-minute refresh interval: memory.1m.py.

import ctypes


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
print(f"RAM {status.load}%")
print("---")
print(f"In use: {(status.total - status.available) / gibibyte:.1f} GiB")
print(f"Total: {status.total / gibibyte:.1f} GiB")
