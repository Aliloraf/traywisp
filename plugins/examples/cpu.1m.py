#!/usr/bin/env python3
# <xbar.title>Processor</xbar.title>
# <xbar.version>v1.0</xbar.version>
# <xbar.author>TrayWisp contributors</xbar.author>
# <xbar.desc>Shows how busy the processors were during one second. Example plugin.</xbar.desc>
# <xbar.dependencies>python3</xbar.dependencies>
#
# Compares two readings of GetSystemTimes, one second apart, through ctypes (standard library only).
# The file name sets a one-minute refresh interval: cpu.1m.py.

import ctypes
import os
import time


def read():
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    idle, kernel, user = ctypes.c_uint64(), ctypes.c_uint64(), ctypes.c_uint64()
    if not kernel32.GetSystemTimes(ctypes.byref(idle), ctypes.byref(kernel), ctypes.byref(user)):
        raise ctypes.WinError(ctypes.get_last_error())

    # The kernel time includes the idle time.
    return idle.value, kernel.value + user.value


idle_before, total_before = read()
time.sleep(1)
idle_after, total_after = read()
total = total_after - total_before
busy = 100 * (total - (idle_after - idle_before)) / total if total > 0 else 0

print(f"CPU {min(max(busy, 0), 100):.0f}%")
print("---")
print(f"Logical processors: {os.cpu_count()}")
