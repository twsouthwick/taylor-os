"""Collect and summarize Taylor OS line coverage without a coverage threshold."""

import argparse
from collections import defaultdict
from functools import cache
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[1]
SOURCE_ROOT = ROOT / "src"
Line = tuple[Path, int]


def project_assembly(project: Path):
    return ET.parse(project).findtext("./PropertyGroup/AssemblyName") or project.stem


@cache
def source_owner(directory: Path):
    if not directory.is_relative_to(SOURCE_ROOT):
        return None
    projects = sorted(directory.glob("*.csproj"))
    if len(projects) == 1:
        return project_assembly(projects[0])
    if projects:
        raise ValueError(f"Ambiguous project under {directory.relative_to(ROOT)}")
    return source_owner(directory.parent)


def read_coverage(directory: Path):
    assemblies: dict[str, dict[Line, bool]] = defaultdict(dict)
    production_assemblies = {project_assembly(project) for project in SOURCE_ROOT.rglob("*.csproj")}
    for report in sorted(directory.rglob("*.cobertura.xml")):
        coverage = ET.parse(report).getroot()
        sources = [ROOT, *(ROOT / source.text for source in coverage.findall("./sources/source") if source.text)]
        for package in coverage.findall("./packages/package"):
            package_assembly = package.attrib["name"]
            for cls in package.findall("./classes/class"):
                filename = cls.attrib["filename"].replace("\\", "/")
                for source in sources:
                    path = (source / filename).resolve()
                    if path.is_relative_to(SOURCE_ROOT) and path.is_file():
                        break
                else:
                    continue
                # Linked files without a project of their own belong to the production assembly that compiled them.
                assembly = source_owner(path.parent)
                if assembly is None:
                    if package_assembly not in production_assemblies:
                        continue
                    assembly = package_assembly
                for line in cls.findall("./lines/line"):
                    lines = assemblies[assembly]
                    key = (path, int(line.attrib["number"]))
                    lines[key] = lines.get(key, False) or int(line.attrib["hits"]) > 0
    if not any(assemblies.values()):
        raise ValueError(f"No Taylor OS source lines found in Cobertura results in {directory}")
    return assemblies


def format_summary(unit, postgres):
    rows = [
        "### Taylor OS line coverage",
        "",
        "Each assembly counts distinct repository source paths and line numbers. Unit percentages use lines"
        " instrumented by either collected run.",
        "",
    ]
    headers = ["Assembly", "Unit coverage"]
    if postgres is not None:
        headers.append("PostgreSQL-only lines")
    rows.extend(["| " + " | ".join(headers) + " |", "| " + " | ".join(["---"] * len(headers)) + " |"])
    for assembly in sorted(unit.keys() | (postgres or {}).keys()):
        unit_lines = unit.get(assembly, {})
        pg_lines = postgres.get(assembly, {}) if postgres is not None else {}
        all_lines = unit_lines.keys() | pg_lines.keys()
        unit_hits = {line for line, hit in unit_lines.items() if hit}
        cells = [assembly, f"{len(unit_hits) / len(all_lines):.1%} ({len(unit_hits)}/{len(all_lines)})"]
        if postgres is not None:
            cells.append(str(sum(hit and line not in unit_hits for line, hit in pg_lines.items())))
        rows.append("| " + " | ".join(cells) + " |")
    return "\n".join(rows) + "\n"


def collect(directory: Path, test_filter: str, args):
    command = [
        "dotnet", "test", "taylor-os.slnx", "--configuration", args.configuration, "--nologo",
        "--filter", test_filter, "--collect", "Code Coverage;Format=cobertura",
        "--results-directory", str(directory),
    ]
    if args.no_build:
        command.append("--no-build")
    if test_filter == "Database=Postgres":
        command.append("-m:1")
    subprocess.run(command, cwd=ROOT, stdout=sys.stderr, check=True)
    return read_coverage(directory)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--postgres", action="store_true", help="also collect PostgreSQL coverage via the AppHost")
    parser.add_argument("--configuration", default="Debug")
    parser.add_argument("--no-build", action="store_true")
    args = parser.parse_args()

    try:
        with TemporaryDirectory(prefix="tayos-coverage-") as results:
            unit = collect(Path(results) / "unit", "Category!=Integration", args)
            postgres = collect(Path(results) / "postgres", "Database=Postgres", args) if args.postgres else None
            print(format_summary(unit, postgres), end="")
    except (OSError, ValueError, ET.ParseError, subprocess.CalledProcessError) as error:
        print(f"Coverage report unavailable: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
