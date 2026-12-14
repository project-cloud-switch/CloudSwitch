"""Union executable lines across the unit-test assemblies. Never count generated migrations."""
import os
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

lines = {}
for report in Path(sys.argv[1]).rglob("coverage.cobertura.xml"):
    for cls in ET.parse(report).iter("class"):
        path = cls.attrib["filename"].replace("\\", "/")
        if "/Migrations/" in path or ".Tests/" in path:
            continue
        for line in cls.findall("lines/line"):
            key = (path, int(line.attrib["number"]))
            lines[key] = lines.get(key, False) or int(line.attrib["hits"]) > 0

def summary(name, subset):
    hits = sum(subset.values())
    total = len(subset)
    if not total:
        raise SystemExit(f"No coverage data for {name}")
    message = f"{name}: {hits}/{total} ({hits/total:.2%})"
    print(message)
    if "GITHUB_STEP_SUMMARY" in os.environ:
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a") as out:
            print("- " + message, file=out)
    return hits / total

summary("All application lines", lines)
business = {k: v for k, v in lines.items() if any(part in k[0] for part in (
    "/Domain/", "/Services/", "/Orchestration/", "/Delivery/", "/Validation/", "/Subscriptions/"))}
for folder in sorted({Path(k[0]).parent.name for k in business}):
    summary(folder, {k: v for k, v in business.items() if Path(k[0]).parent.name == folder})
if summary("Business logic", business) <= 0.60:
    raise SystemExit("Business line coverage must exceed 60%")
