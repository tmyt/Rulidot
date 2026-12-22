#!/bin/sh
# speedometer.sh: Speedometer in headless Chromium (eng/browser-bench/sp-run.py, on the data disk install.sh makes),
# its score from the "[sp] json" line.
python3 -I /bench/sp-run.py /sp "${SP_QUERY:-iterationCount=1}" "${SP_LIMIT:-3600}" | tee /tmp/sp.log
python3 -I -c '
import json, sys
for line in open("/tmp/sp.log"):
    if line.startswith("[sp] json "):
        r = json.loads(line[len("[sp] json "):])
        print("@@ score value=%s unit=score" % r["metrics"]["Score"]["mean"])
        print("@@ total value=%.1f unit=s" % r["total_s"])
'
