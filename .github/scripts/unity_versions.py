"""Resolve the pinned Unity versions or check GameCI for newer patches."""

import argparse
import json
import os
import re
from urllib.parse import urlencode
from urllib.request import urlopen

ENGINE_VERSION = re.compile(r"(\d+)\.(\d+)\.(\d+)f(\d+)")
GAMECI_TAGS = "https://hub.docker.com/v2/repositories/unityci/editor/tags/"


def version_key(version):
    match = ENGINE_VERSION.fullmatch(version)
    if not match:
        raise ValueError(f"Not a stable Unity version: {version!r}")
    return tuple(map(int, match.groups()))


def tags_for_prefix(prefix):
    for page in range(1, 11):
        query = urlencode({"name": prefix, "page_size": 100, "page": page})
        with urlopen(f"{GAMECI_TAGS}?{query}", timeout=30) as response:
            tags = json.load(response)
        if tags["count"] > 1000:
            if len(prefix.rsplit(".", 1)[-1]) >= 1:
                raise RuntimeError(f"Too many GameCI tags for {prefix}")
            # Anonymous Docker Hub requests cannot enumerate beyond offset 900.
            for digit in "0123456789":
                yield from tags_for_prefix(prefix + digit)
            return
        yield from tags["results"]
        if not tags["next"]:
            return
    raise RuntimeError(f"Too many GameCI tag pages for {prefix}")


def gameci_versions(series):
    pattern = re.compile(r"ubuntu-(\d+\.\d+\.\d+f\d+)-linux-il2cpp-4")
    prefix = f"ubuntu-{series[0]}.{series[1]}."
    for tag in tags_for_prefix(prefix):
        match = pattern.fullmatch(tag["name"])
        if match and version_key(match[1])[:2] == series and any(
            image["os"] == "linux" and image["architecture"] == "amd64"
            for image in tag["images"]
        ):
            yield match[1]


def select_latest(pinned):
    selected = []
    for version in pinned:
        latest = max(gameci_versions(version_key(version)[:2]), key=version_key, default=None)
        if latest is None or version_key(latest) < version_key(version):
            raise RuntimeError(f"No GameCI image at or above pinned version {version}")
        selected.append(latest)
    return selected


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--latest", action="store_true")
    args = parser.parse_args()
    configured = os.environ.get("UNITY_SUPPORTED_LTS_VERSIONS")
    if not configured or not configured.strip():
        parser.error("Set the repository Actions variable UNITY_SUPPORTED_LTS_VERSIONS to a JSON array of Unity versions.")
    try:
        pinned = json.loads(configured)
    except json.JSONDecodeError as error:
        parser.error(f"UNITY_SUPPORTED_LTS_VERSIONS is not valid JSON: {error.msg}")
    if not isinstance(pinned, list) or not pinned or not all(isinstance(version, str) for version in pinned):
        raise ValueError("UNITY_SUPPORTED_LTS_VERSIONS must be a nonempty JSON array of version strings")
    if len({version_key(version)[:2] for version in pinned}) != len(pinned):
        raise ValueError("Pin exactly one version per Unity series")
    selected = select_latest(pinned) if args.latest else pinned
    print(f"Pinned: {', '.join(pinned)}; selected: {', '.join(selected)}")
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as outputs:
        print(f"versions={json.dumps(selected)}", file=outputs)
        print(f"changed={str(selected != pinned).lower()}", file=outputs)


if __name__ == "__main__":
    main()
