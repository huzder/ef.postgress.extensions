#!/usr/bin/env python3
"""Hash deterministic, version-neutral compiler output plus effective package inputs."""
import hashlib
import json
import pathlib
import subprocess
import sys
import xml.etree.ElementTree as ET

ROOT = pathlib.Path(__file__).resolve().parents[1]
LIB = ROOT / "ef.postgress.extensions"
GEN = ROOT / "ef.postgress.extensions.Generator"
TFMS = {9: "net8.0", 10: "net10.0", 11: "net11.0"}


def digest(data):
    return hashlib.sha256(data).hexdigest()


def build(major):
    # No PDB / commit / build path / release version in the comparison DLLs.
    # The real release build retains Portable PDBs, Source Link and its version.
    subprocess.run([
        "dotnet", "build", str(LIB / "ef.postgress.extensions.csproj"),
        "-c", "Release", "-t:Rebuild",
        f"-p:EfCoreMajor={major}", "-p:Version=0.0.0",
        "-p:AssemblyVersion=0.0.0.0", "-p:FileVersion=0.0.0.0",
        "-p:InformationalVersion=0.0.0", "-p:IncludeSourceRevisionInInformationalVersion=false",
        "-p:SourceRevisionId=0000000000000000000000000000000000000000",
        "-p:Deterministic=true", "-p:ContinuousIntegrationBuild=true",
        "-p:EnableSourceLink=false", "-p:DebugType=none", "-p:DebugSymbols=false",
        "-p:EmbedAllSources=false", "-p:EmbedUntrackedSources=false",
        f"-p:PathMap={ROOT}=/_/",
    ], cwd=ROOT, check=True, stdout=sys.stderr)


def dependencies(project, major):
    assets = json.loads((project / f"obj/ef{major}/project.assets.json").read_text())
    return {
        "resolved": sorted(k for k, v in assets["libraries"].items() if v["type"] == "package"),
        "declared": {
            framework: info.get("dependencies", {})
            for framework, info in assets["project"]["frameworks"].items()
        },
    }


def fingerprint():
    result = {"format": 1, "adapters": {}, "buildAssets": {}}
    for major, tfm in TFMS.items():
        build(major)
        result["adapters"][str(major)] = {
            "runtime": digest((LIB / f"bin/ef{major}/Release/{tfm}/ef.postgress.extensions.dll").read_bytes()),
            "generator": digest((GEN / f"bin/ef{major}/Release/netstandard2.0/ef.postgress.extensions.Generator.dll").read_bytes()),
            "runtimeDependencies": dependencies(LIB, major),
            "generatorDependencies": dependencies(GEN, major),
        }

    for project in (LIB, GEN):
        for folder in ("build", "buildTransitive", "buildMultiTargeting"):
            for path in sorted((project / folder).rglob("*")):
                if path.is_file():
                    result["buildAssets"][path.relative_to(ROOT).as_posix()] = digest(path.read_bytes())

    # Include packing configuration (not the default preview version) so changes
    # to symbol/source assets and other package behavior can trigger a release.
    for path in (LIB / "ef.postgress.extensions.csproj", GEN / "ef.postgress.extensions.Generator.csproj"):
        tree = ET.parse(path)
        for parent in tree.iter():
            for child in list(parent):
                if child.tag in ("Version", "PackageVersion", "PackagePreview"):
                    parent.remove(child)
        result["buildAssets"][path.relative_to(ROOT).as_posix()] = digest(ET.tostring(tree.getroot()))
    return result


if __name__ == "__main__":
    output = pathlib.Path(sys.argv[1])
    output.write_text(json.dumps(fingerprint(), sort_keys=True, indent=2) + "\n")
