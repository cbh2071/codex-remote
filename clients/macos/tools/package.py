"""Build a self-contained macOS application and preserve executable modes in ZIP."""
import argparse
import json
import os
import plistlib
import shutil
import stat
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def notices(executable_dir, destination, assets):
    destination.mkdir(parents=True, exist_ok=True)
    cache_roots = list(map(Path, assets["packageFolders"]))
    manifest = json.loads((executable_dir / "Suixing.deps.json").read_text("utf-8-sig"))
    permission = (ROOT / "LICENSE").read_text().split("Permission is hereby", 1)[1]
    for package, detail in manifest["libraries"].items():
        if detail["type"] == "project":
            continue
        name, version = package.split("/")
        lookup = name.removeprefix("runtimepack.").lower()
        pkg = next((c / lookup / version for c in cache_roots if (c / lookup / version).is_dir()), None)
        if pkg is None:
            raise RuntimeError("Missing redistribution metadata for " + package)
        spec = ET.parse(next(pkg.glob("*.nuspec"))).getroot().find("{*}metadata")
        out = destination / (name + "-" + version)
        out.mkdir(exist_ok=True)
        found = False
        for source in pkg.iterdir():
            if source.is_file() and any(s in source.name.lower() for s in ("license", "notice", "copying")):
                shutil.copy2(source, out / source.name)
                found = True
        author = spec.findtext("{*}copyright") or spec.findtext("{*}authors") or name
        license_text = spec.findtext("{*}license") or ""
        (out / "package.txt").write_text(package + "\n" + author + "\n" + license_text + "\n", encoding="utf-8")
        if not found:
            if license_text != "MIT":
                raise RuntimeError("Review redistribution terms for " + package)
            (out / "LICENSE.txt").write_text("MIT License\n\n" + author + "\n\nPermission is hereby" + permission, encoding="utf-8")


def build(rid):
    dist = ROOT / "dist"
    dist.mkdir(exist_ok=True)
    project = ROOT / "src" / "Suixing.csproj"
    cli = os.environ.get("DOTNET", "dotnet")
    subprocess.run([cli, "restore", str(project), "--locked-mode"], check=True)
    with tempfile.TemporaryDirectory(dir=dist) as temp:
        app = Path(temp) / "Suixing.app"
        contents = app / "Contents"
        mac = contents / "MacOS"
        subprocess.run([cli, "publish", str(project), "-c", "Release", "-r", rid,
                        "--self-contained", "true", "--no-restore", "-o", str(mac),
                        "-p:DebugType=None", "-p:DebugSymbols=false"], check=True)
        (mac / "Suixing").chmod(0o755)
        info = dict(CFBundleName="Suixing", CFBundleDisplayName="随行", CFBundleExecutable="Suixing",
                    CFBundleIdentifier="org.suixing.mac", CFBundlePackageType="APPL",
                    CFBundleVersion="3", CFBundleShortVersionString="0.2.0", NSHighResolutionCapable=True,
                    NSLocalNetworkUsageDescription="随行通过局域网连接你已配对的 Windows 电脑。")
        (contents / "Info.plist").write_bytes(plistlib.dumps(info))
        resources = contents / "Resources"
        notices(mac, resources / "licenses", json.loads((ROOT / "src/obj/project.assets.json").read_text("utf-8-sig")))
        for name in ["LICENSE", "README.md", "THIRD-PARTY.md"]:
            shutil.copy2(ROOT / name, resources / name)
        output = dist / rid
        output.mkdir(exist_ok=True)
        if sys.platform == "darwin":
            subprocess.run(["codesign", "--force", "--deep", "--sign", "-", str(app)], check=True)
            subprocess.run(["codesign", "--verify", "--deep", "--strict", str(app)], check=True)
        archive = dist / ("Suixing-" + rid + ".zip")
        tempzip = Path(temp) / "bundle.zip"
        with zipfile.ZipFile(tempzip, "w", zipfile.ZIP_DEFLATED, compresslevel=5) as z:
            for path in sorted(app.rglob("*")):
                if path.is_file():
                    entry = zipfile.ZipInfo.from_file(path, path.relative_to(app.parent))
                    entry.create_system = 3
                    mode = 0o755 if path.name == "Suixing" or path.suffix == ".dylib" else 0o644
                    entry.external_attr = (stat.S_IFREG | mode) << 16
                    z.writestr(entry, path.read_bytes(), compress_type=zipfile.ZIP_DEFLATED)
        os.replace(tempzip, archive)
        target = output / app.name
        if target.exists():
            shutil.rmtree(target)
        shutil.move(str(app), target)
        print(archive)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("rid", choices=["osx-arm64", "osx-x64"])
    build(parser.parse_args().rid)

