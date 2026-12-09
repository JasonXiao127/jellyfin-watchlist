#!/usr/bin/env python3
"""Validate the plugin metadata in build.yaml and its copies elsewhere.

Checks build.yaml syntax, then (when the repo files are present) cross-checks
the copies that must agree with it: Directory.Build.props version, csproj
framework and Jellyfin package version, the Plugin.cs GUID, and the config
page plugin id. manifest.json is updated by the release workflow on a tag,
so it is allowed to lag build.yaml while a version is still in development.
"""

import re
import sys
from pathlib import Path

try:
    import yaml
except ImportError:
    sys.exit("PyYAML is required (pip install pyyaml)")

VERSION_RE = re.compile(r"^\d+\.\d+\.\d+\.\d+$")
GUID_RE = re.compile(r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")
GUID_IN_TEXT_RE = re.compile(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")


def cross_check(root: Path, data: dict, errors: list[str]) -> None:
    """Check the repo copies of version/guid/framework against build.yaml."""
    version = str(data.get("version", ""))
    target_abi = str(data.get("targetAbi", ""))
    guid = str(data.get("guid", ""))

    props = root / "Directory.Build.props"
    if props.exists():
        match = re.search(r"<Version>([^<]+)</Version>", props.read_text(encoding="utf-8"))
        if match and match.group(1).strip() != version:
            errors.append(
                f"Directory.Build.props version '{match.group(1).strip()}' != build.yaml version '{version}'"
            )

    csproj = root / "Jellyfin.Plugin.Watchlist" / "Jellyfin.Plugin.Watchlist.csproj"
    if csproj.exists():
        text = csproj.read_text(encoding="utf-8")
        framework = str(data.get("framework", ""))
        match = re.search(r"<TargetFramework>([^<]+)</TargetFramework>", text)
        if framework and match and match.group(1).strip() != framework:
            errors.append(
                f"csproj TargetFramework '{match.group(1).strip()}' != build.yaml framework '{framework}'"
            )
        match = re.search(r'PackageReference Include="Jellyfin\.Controller" Version="([^"]+)"', text)
        if match:
            pkg = match.group(1).strip()
            # targetAbi has four parts (12.2.0.0); the package version has three (12.2.0).
            if pkg != target_abi and f"{pkg}.0" != target_abi:
                errors.append(
                    f"csproj Jellyfin.Controller version '{pkg}' != build.yaml targetAbi '{target_abi}'"
                )

    plugin_cs = root / "Jellyfin.Plugin.Watchlist" / "Plugin.cs"
    if plugin_cs.exists():
        found = {g.lower() for g in GUID_IN_TEXT_RE.findall(plugin_cs.read_text(encoding="utf-8"))}
        if guid.lower() not in found:
            errors.append("Plugin.cs does not contain the build.yaml GUID")

    config_page = root / "Jellyfin.Plugin.Watchlist" / "Configuration" / "configPage.html"
    if config_page.exists():
        match = re.search(r"pluginId\s*=\s*'([^']+)'", config_page.read_text(encoding="utf-8"))
        if match and match.group(1).lower() != guid.lower():
            errors.append(
                f"configPage.html pluginId '{match.group(1)}' != build.yaml GUID '{guid}'"
            )


def main() -> None:
    if len(sys.argv) != 2:
        sys.exit("usage: check-build-yaml.py <build.yaml>")

    path = Path(sys.argv[1])
    data = yaml.safe_load(path.read_text(encoding="utf-8")) or {}
    errors: list[str] = []

    version = str(data.get("version", ""))
    if not VERSION_RE.fullmatch(version):
        errors.append(f"version '{version}' must have four numeric parts, for example 0.3.0.0")

    target_abi = str(data.get("targetAbi", ""))
    if not VERSION_RE.fullmatch(target_abi):
        errors.append(f"targetAbi '{target_abi}' must have four numeric parts, for example 12.2.0.0")

    guid = str(data.get("guid", ""))
    if not GUID_RE.fullmatch(guid):
        errors.append(f"guid '{guid}' is not a valid plugin GUID")

    artifacts = data.get("artifacts") or []
    if not any(str(name).lower().endswith(".dll") for name in artifacts):
        errors.append("artifacts must contain at least one .dll")

    for field in ("name", "overview", "description", "changelog"):
        if not str(data.get(field, "")).strip():
            errors.append(f"{field} must not be empty")

    # Repo root is the parent of scripts/ when this file lives in-tree;
    # falls back to the build.yaml location's directory.
    root = Path(__file__).resolve().parent.parent
    if not (root / "Directory.Build.props").exists():
        root = path.resolve().parent
    cross_check(root, data, errors)

    if errors:
        for error in errors:
            print(f"build.yaml: {error}", file=sys.stderr)
        sys.exit(1)

    print(f"build.yaml OK: {data.get('name', 'plugin')} {version} (targetAbi {target_abi})")


if __name__ == "__main__":
    main()
