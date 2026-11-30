#!/usr/bin/env python3
# <xbar.title>Sparkline demonstration (JSON)</xbar.title>
# <xbar.version>v1.0</xbar.version>
# <xbar.author>TrayWisp contributors</xbar.author>
# <xbar.desc>Draws an invented curve as a sparkline. Demonstration data, not a measurement. Example plugin.</xbar.desc>
# <xbar.dependencies>python3</xbar.dependencies>
#
# Every sparkline is complete in itself: the plugin prints all of its values, from 0 to 100, each time.
# TrayWisp keeps no history. A real plugin would keep its own samples, or ask for them.
# The file name sets a ten-minute refresh interval: sparkline-json.10m.py.

import json
import math
import time

start = int(time.time() // 600)
samples = [round(50 + 45 * math.sin((start + i) / 3), 1) for i in range(32)]

output = {
    "titles": [
        {
            "text": "Demo",
            "format": {"tooltip": "Demonstration data, not a measurement"},
            "visual": {"icon": "activity", "sparkline": samples},
        }
    ],
    "items": [
        {"type": "item", "text": "Demonstration data, not a measurement", "disabled": True},
        {"type": "item", "text": f"Latest value: {samples[-1]}"},
    ],
}

print("TRAYWISP-JSON/1")
print(json.dumps(output))
