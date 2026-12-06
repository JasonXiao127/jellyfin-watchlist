#!/usr/bin/env python3
"""Validate the plugin metadata in build.yaml.

This intentionally checks only build.yaml. manifest.json is updated by the
release workflow on a tag, so it is allowed to lag build.yaml while a version
is still in development.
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

    if errors:
        for error in errors:
            print(f"build.yaml: {error}", file=sys.stderr)
        sys.exit(1)

    print(f"build.yaml OK: {data.get('name', 'plugin')} {version} (targetAbi {target_abi})")


if __name__ == "__main__":
    main()
