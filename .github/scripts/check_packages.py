#!/usr/bin/env python3
"""Package checks for ci.yml and publish.yml. Run from the repository root.

check_packages.py floors <base-ref> <head-ref>
    Prints "<package> <old> -> <new>" for each provider whose floor (the lower bound of its range in
    Directory.Packages.props) rises between two git refs. Apps inherit the floor as their minimum, so
    CI fails on any output unless the PR has the floor-bump label.

check_packages.py nupkgs <dir>
    Checks every .nupkg in <dir>: exactly one per project in src/ and none else, all at one version, and each dependency
    as Global Constraints set it. A provider ships [<floor>, <upper>) with the floor from
    Directory.Packages.props, a security floor ships its central version as a minimum, a package of this
    repo is pinned at exactly [<version>], and any other dependency fails until it is added here.
"""

import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

# The dependencies the packages ship as ranges, with their exclusive upper bounds.
PROVIDERS = {
    "RudderAnalytics": "3.0.0",
    "OpenAI": "3.0.0",
    "ModelContextProtocol": "3.0.0",
    "Microsoft.Extensions.AI.Abstractions": "12.0.0",
    "Microsoft.Extensions.AI": "12.0.0",
}
# Transitive dependencies the packages raise to a patched minimum, shipped with no upper bound.
SECURITY_FLOORS = ("System.Text.Json",)
OWN = "RudderStack.AI"

# MSBuild evaluates the file, so a property or the layout can't hide a version.
PRINT_PROJECT = """<Project>
  <Import Project="Directory.Packages.props" />
  <Target Name="Print">
    <WriteLinesToFile File="$(Out)" Lines="@(PackageVersion->'%(Identity)|%(Version)')" Overwrite="true" />
  </Target>
</Project>
"""


def central_versions(props):
    """Maps each PackageVersion of a Directory.Packages.props text to its evaluated Version."""
    with tempfile.TemporaryDirectory() as tmp:
        directory = Path(tmp)
        (directory / "Directory.Packages.props").write_text(props)
        (directory / "print.proj").write_text(PRINT_PROJECT)
        out = directory / "versions.txt"
        subprocess.run(
            ["dotnet", "msbuild", str(directory / "print.proj"), "-t:Print", "-p:Out=" + str(out), "-nologo", "-v:q"],
            check=True,
            stdout=subprocess.DEVNULL,
        )
        lines = out.read_text().splitlines() if out.exists() else []
        return dict(line.split("|", 1) for line in lines if line)


def floor(version):
    """Lower bound of a NuGet version or range: "1.2.3" and "[1.2.3, 2.0.0)" give "1.2.3", "(, 2.0.0)" gives "0"."""
    v = version.strip()
    if v[:1] in ("[", "("):
        v = v[1:].split(",")[0].rstrip("])")
    return v.strip() or "0"


def precedence(version):
    """Sort key for a NuGet version: numeric release parts, then pre-release below release (SemVer 2)."""
    release, _, pre = version.split("+")[0].partition("-")
    parts = [int(p) for p in release.split(".")]
    parts += [0] * (4 - len(parts))
    if not pre:
        return (parts, 1, [])
    labels = [(0, int(i), "") if i.isdigit() else (1, 0, i.lower()) for i in pre.split(".")]
    return (parts, 0, labels)


def provider_floors(ref):
    shown = subprocess.run(["git", "show", ref + ":Directory.Packages.props"], capture_output=True, text=True)
    if shown.returncode != 0:
        # A ref without the file has no floors to raise.
        return {}
    return {name: floor(v) for name, v in central_versions(shown.stdout).items() if name in PROVIDERS}


def raised_floors(base, head):
    old, new = provider_floors(base), provider_floors(head)
    return [
        f"{name} {old[name]} -> {new[name]}"
        for name in sorted(new)
        if name in old and precedence(new[name]) > precedence(old[name])
    ]


def nuspec(package):
    with zipfile.ZipFile(package) as archive:
        name = next(n for n in archive.namelist() if n.endswith(".nuspec") and "/" not in n)
        return ET.fromstring(archive.read(name))


def local(tag):
    return tag.rsplit("}", 1)[-1]


def nupkg_problems(directory, root="."):
    central = central_versions((Path(root) / "Directory.Packages.props").read_text())
    expected_ids = {p.stem for p in (Path(root) / "src").glob("*/*.csproj")}
    problems, versions, ids = [], set(), set()
    for package in sorted(Path(directory).glob("*.nupkg")):
        metadata = next(e for e in nuspec(package) if local(e.tag) == "metadata")
        fields = {local(e.tag): e for e in metadata}
        package_id, version = fields["id"].text, fields["version"].text
        ids.add(package_id)
        versions.add(version)
        for dependency in metadata.iter():
            if local(dependency.tag) != "dependency":
                continue
            name, actual = dependency.get("id"), dependency.get("version")
            if name in PROVIDERS or name in SECURITY_FLOORS:
                if name not in central:
                    problems.append(f"{package_id}: {name} has no PackageVersion in Directory.Packages.props")
                    continue
                want = f"[{floor(central[name])}, {PROVIDERS[name]})" if name in PROVIDERS else central[name]
            elif name == OWN or name.startswith(OWN + "."):
                want = f"[{version}]"
            else:
                problems.append(f"{package_id}: unexpected dependency {name} {actual}; add it to {__file__}")
                continue
            if actual != want:
                problems.append(f"{package_id}: {name} is {actual}, want {want}")
    problems += [f"no package for src project {i}" for i in sorted(expected_ids - ids)]
    problems += [f"unexpected package {i}: no src project builds it" for i in sorted(ids - expected_ids)]
    if len(versions) > 1:
        problems.append("packages have different versions: " + ", ".join(sorted(versions)))
    return problems


def main(argv):
    if len(argv) == 3 and argv[0] == "floors":
        for line in raised_floors(argv[1], argv[2]):
            print(line)
        return 0
    if len(argv) == 2 and argv[0] == "nupkgs":
        problems = nupkg_problems(argv[1])
        for problem in problems:
            print(problem)
        return 1 if problems else 0
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
