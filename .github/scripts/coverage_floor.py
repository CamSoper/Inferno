"""Fail the build when a package's line coverage drops below a floor.

Usage: coverage_floor.py <results-dir> <package-name> <min-percent>
Reads the cobertura file(s) coverlet writes under <results-dir>.
"""
import glob
import sys
import xml.etree.ElementTree as ET

results, package, floor = sys.argv[1], sys.argv[2], float(sys.argv[3])
files = glob.glob(f"{results}/**/coverage.cobertura.xml", recursive=True)
if not files:
    sys.exit(f"no coverage file under {results}")

valid = covered = 0
for f in files:
    for pkg in ET.parse(f).getroot().iter("package"):
        if pkg.get("name") != package:
            continue
        for line in pkg.iter("line"):
            valid += 1
            covered += int(line.get("hits", "0")) > 0

if valid == 0:
    sys.exit(f"package {package} not found in coverage")
pct = 100.0 * covered / valid
print(f"{package}: {pct:.1f}% of {valid} lines covered (floor {floor:.0f}%)")
if pct < floor:
    sys.exit(f"coverage {pct:.1f}% is below the {floor:.0f}% floor")
