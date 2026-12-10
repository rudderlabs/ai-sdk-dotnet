#!/usr/bin/env python3
"""Tests for check_packages.py. Needs git and dotnet on PATH.

Usage: python3 .github/scripts/test_check_packages.py
"""

import os
import subprocess
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path

sys.dont_write_bytecode = True  # no __pycache__ in the repo
sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_packages  # noqa: E402


def props(*versions, properties=""):
    items = "\n".join(f'    <PackageVersion Include="{n}" Version="{v}" />' for n, v in versions)
    return f"""<Project>
  <PropertyGroup>
{properties}
  </PropertyGroup>
  <ItemGroup>
{items}
  </ItemGroup>
</Project>
"""


class VersionTests(unittest.TestCase):
    def test_floor(self):
        cases = {
            "2.0.3": "2.0.3",
            "[2.0.3, 3.0.0)": "2.0.3",
            "[ 2.0.3 , 3.0.0 )": "2.0.3",
            "(2.0.3,3.0.0]": "2.0.3",
            "[2.0.3]": "2.0.3",
            "(, 3.0.0)": "0",
        }
        for version, want in cases.items():
            self.assertEqual(check_packages.floor(version), want, version)

    def test_precedence(self):
        ascending = [
            ("1.9.0", "1.10.0"),
            ("1.0.0-rc.1", "1.0.0"),
            ("1.0.0-alpha.1", "1.0.0-alpha.beta"),
            ("1.0.0-rc.9", "1.0.0-rc.10"),
            ("1.0.0-alpha", "1.0.0-alpha.1"),
            ("1.0.0", "1.0.0.1"),
        ]
        for lower, higher in ascending:
            self.assertLess(check_packages.precedence(lower), check_packages.precedence(higher), (lower, higher))
        self.assertEqual(check_packages.precedence("1.0"), check_packages.precedence("1.0.0+build"))
        self.assertEqual(check_packages.precedence("1.0.0-RC.1"), check_packages.precedence("1.0.0-rc.1"))


class FloorsTests(unittest.TestCase):
    def setUp(self):
        self.cwd = os.getcwd()
        self.repo = tempfile.TemporaryDirectory()
        os.chdir(self.repo.name)
        subprocess.run(["git", "init", "-q"], check=True)

    def tearDown(self):
        os.chdir(self.cwd)
        self.repo.cleanup()

    def commit(self, text):
        Path("Directory.Packages.props").write_text(text)
        subprocess.run(["git", "add", "Directory.Packages.props"], check=True)
        subprocess.run(
            # No hooks: this throwaway repo holds only test fixtures.
            ["git", "-c", "core.hooksPath=/dev/null", "-c", "user.name=test", "-c", "user.email=test@example.com"]
            + ["commit", "-q", "--allow-empty", "-m", "test"],
            check=True,
        )

    def expect(self, base, head, want):
        self.commit(base)
        self.commit(head)
        self.assertEqual(check_packages.raised_floors("HEAD^1", "HEAD"), want)

    def test_range_raise(self):
        self.expect(
            props(("RudderAnalytics", "[2.0.3, 3.0.0)")),
            props(("RudderAnalytics", "[2.1.0, 3.0.0)")),
            ["RudderAnalytics 2.0.3 -> 2.1.0"],
        )

    def test_raise_through_a_property(self):
        self.expect(
            props(("RudderAnalytics", "[$(RudderAnalyticsFloor), 3.0.0)"), properties="    <RudderAnalyticsFloor>2.0.3</RudderAnalyticsFloor>"),
            props(("RudderAnalytics", "[$(RudderAnalyticsFloor), 3.0.0)"), properties="    <RudderAnalyticsFloor>2.0.4</RudderAnalyticsFloor>"),
            ["RudderAnalytics 2.0.3 -> 2.0.4"],
        )

    def test_plain_version_raise(self):
        self.expect(props(("OpenAI", "2.1.0")), props(("OpenAI", "2.2.0")), ["OpenAI 2.1.0 -> 2.2.0"])

    def test_every_provider(self):
        names = ["Microsoft.Extensions.AI.Abstractions", "ModelContextProtocol", "OpenAI", "RudderAnalytics"]
        self.expect(
            props(*[(n, "[1.0.0, 3.0.0)") for n in names]),
            props(*[(n, "[1.0.1, 3.0.0)") for n in names]),
            [f"{n} 1.0.0 -> 1.0.1" for n in names],
        )

    def test_pre_release_to_release(self):
        self.expect(
            props(("OpenAI", "[2.1.0-beta.1, 3.0.0)")),
            props(("OpenAI", "[2.1.0, 3.0.0)")),
            ["OpenAI 2.1.0-beta.1 -> 2.1.0"],
        )

    def test_not_raised(self):
        cases = {
            "lowered": ("[2.0.3, 3.0.0)", "[2.0.2, 3.0.0)"),
            "unchanged": ("[2.0.3, 3.0.0)", "[2.0.3, 3.0.0)"),
            "upper bound only": ("[2.0.3, 3.0.0)", "[2.0.3, 4.0.0)"),
        }
        for name, (base, head) in cases.items():
            with self.subTest(name):
                self.expect(props(("RudderAnalytics", base)), props(("RudderAnalytics", head)), [])

    def test_ignores_pins_and_new_providers(self):
        self.expect(
            props(("xunit.v3", "[4.0.3]")),
            props(("xunit.v3", "[4.1.0]"), ("OpenAI", "[2.1.0, 3.0.0)")),
            [],
        )


class NupkgTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        (self.root / "Directory.Packages.props").write_text(
            props(
                ("RudderAnalytics", "[$(RudderAnalyticsFloor), 3.0.0)"),
                ("OpenAI", "[2.1.0, 3.0.0)"),
                ("xunit.v3", "[4.0.3]"),
                properties="    <RudderAnalyticsFloor>2.0.3</RudderAnalyticsFloor>",
            )
        )
        for project in ("RudderStack.AI", "RudderStack.AI.OpenAI"):
            (self.root / "src" / project).mkdir(parents=True)
            (self.root / "src" / project / (project + ".csproj")).write_text("<Project />")
        self.out = self.root / "artifacts"
        self.out.mkdir()

    def tearDown(self):
        self.tmp.cleanup()

    def pack(self, package_id, version, *dependencies):
        deps = "".join(f'<dependency id="{n}" version="{v}" exclude="Build,Analyzers" />' for n, v in dependencies)
        nuspec = (
            '<?xml version="1.0" encoding="utf-8"?>'
            '<package xmlns="http://schemas.microsoft.com/packaging/2012/06/nuspec.xsd"><metadata>'
            f"<id>{package_id}</id><version>{version}</version>"
            f'<dependencies><group targetFramework="net8.0">{deps}</group></dependencies>'
            "</metadata></package>"
        )
        with zipfile.ZipFile(self.out / f"{package_id}.{version}.nupkg", "w") as archive:
            archive.writestr(package_id + ".nuspec", nuspec)

    def problems(self):
        return check_packages.nupkg_problems(self.out, self.root)

    def test_mcp_range_and_exact_core(self):
        central = self.root / "Directory.Packages.props"
        central.write_text(central.read_text().replace("</ItemGroup>", '<PackageVersion Include="ModelContextProtocol" Version="[2.0.0, 3.0.0)" /></ItemGroup>'))
        project = self.root / "src" / "RudderStack.AI.ModelContextProtocol"
        project.mkdir()
        (project / "RudderStack.AI.ModelContextProtocol.csproj").write_text("<Project />")
        self.pack("RudderStack.AI", "1.2.3", ("RudderAnalytics", "[2.0.3, 3.0.0)"))
        self.pack("RudderStack.AI.OpenAI", "1.2.3", ("RudderStack.AI", "[1.2.3]"), ("OpenAI", "[2.1.0, 3.0.0)"))
        self.pack("RudderStack.AI.ModelContextProtocol", "1.2.3", ("RudderStack.AI", "[1.2.3]"), ("ModelContextProtocol", "[2.0.0, 3.0.0)"))
        self.assertEqual(self.problems(), [])
        self.pack("RudderStack.AI.ModelContextProtocol", "1.2.3", ("ModelContextProtocol", "[2.4.1]"))
        self.assertEqual(self.problems(), ["RudderStack.AI.ModelContextProtocol: ModelContextProtocol is [2.4.1], want [2.0.0, 3.0.0)"])

    def test_expected_ranges(self):
        self.pack("RudderStack.AI", "1.2.3", ("RudderAnalytics", "[2.0.3, 3.0.0)"))
        self.pack("RudderStack.AI.OpenAI", "1.2.3", ("RudderStack.AI", "[1.2.3]"), ("OpenAI", "[2.1.0, 3.0.0)"))
        self.assertEqual(self.problems(), [])

    def test_wrong_ranges(self):
        self.pack("RudderStack.AI", "1.2.3", ("RudderAnalytics", "2.0.3"))
        self.pack("RudderStack.AI.OpenAI", "1.2.3", ("RudderStack.AI", "1.2.3"), ("OpenAI", "[2.1.0, 4.0.0)"))
        self.assertEqual(
            self.problems(),
            [
                "RudderStack.AI: RudderAnalytics is 2.0.3, want [2.0.3, 3.0.0)",
                "RudderStack.AI.OpenAI: RudderStack.AI is 1.2.3, want [1.2.3]",
                "RudderStack.AI.OpenAI: OpenAI is [2.1.0, 4.0.0), want [2.1.0, 3.0.0)",
            ],
        )

    def test_security_floor_ships_as_a_minimum(self):
        central = self.root / "Directory.Packages.props"
        central.write_text(central.read_text().replace("</ItemGroup>", '<PackageVersion Include="System.Text.Json" Version="10.0.16" /></ItemGroup>'))
        self.pack("RudderStack.AI", "1.2.3", ("RudderAnalytics", "[2.0.3, 3.0.0)"))
        self.pack("RudderStack.AI.OpenAI", "1.2.3", ("RudderStack.AI", "[1.2.3]"), ("System.Text.Json", "10.0.16"))
        self.assertEqual(self.problems(), [])
        self.pack("RudderStack.AI.OpenAI", "1.2.3", ("RudderStack.AI", "[1.2.3]"), ("System.Text.Json", "[10.0.16]"))
        self.assertEqual(self.problems(), ["RudderStack.AI.OpenAI: System.Text.Json is [10.0.16], want 10.0.16"])

    def test_unexpected_dependency_missing_package_and_split_versions(self):
        self.pack("RudderStack.AI", "1.2.3", ("Newtonsoft.Json", "13.0.3"))
        self.pack("RudderStack.AI.Extra", "1.2.4")
        problems = self.problems()
        self.assertEqual(len(problems), 4, problems)
        self.assertTrue(problems[0].startswith("RudderStack.AI: unexpected dependency Newtonsoft.Json 13.0.3"), problems[0])
        self.assertEqual(problems[1], "no package for src project RudderStack.AI.OpenAI")
        self.assertEqual(problems[2], "unexpected package RudderStack.AI.Extra: no src project builds it")
        self.assertEqual(problems[3], "packages have different versions: 1.2.3, 1.2.4")

    def test_extra_package_at_the_same_version(self):
        self.pack("RudderStack.AI", "1.2.3", ("RudderAnalytics", "[2.0.3, 3.0.0)"))
        self.pack("RudderStack.AI.OpenAI", "1.2.3", ("RudderStack.AI", "[1.2.3]"), ("OpenAI", "[2.1.0, 3.0.0)"))
        self.pack("RudderStack.AI.InternalProbe", "1.2.3")
        self.assertEqual(self.problems(), ["unexpected package RudderStack.AI.InternalProbe: no src project builds it"])


if __name__ == "__main__":
    unittest.main()
