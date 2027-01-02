"""Build one DocFX site per source revision without requiring Unity assemblies."""

import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
from html.parser import HTMLParser
from urllib.parse import unquote, urlsplit
from urllib.request import urlopen


def sdk_version():
    version = os.environ.get("SDK_OVERRIDE", "")
    if not version:
        url = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json"
        with urlopen(url, timeout=30) as response:
            releases = json.load(response)["releases-index"]
        version = max(
            (entry["latest-sdk"] for entry in releases
             if entry["support-phase"] in {"active", "maintenance"}
             and re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", entry["latest-sdk"])),
            key=lambda value: tuple(map(int, value.split("."))),
        )
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version):
        raise ValueError("Expected an exact stable .NET SDK version")
    return version


class Page(HTMLParser):
    def __init__(self, path):
        super().__init__()
        self.links = []
        self.ids = set()
        self.feed(path.read_text(encoding="utf-8"))

    def handle_starttag(self, tag, attributes):
        attributes = dict(attributes)
        if attributes.get("id"):
            self.ids.add(attributes["id"])
        if tag == "a" and attributes.get("href"):
            self.links.append(attributes["href"])


def verify_site(site):
    for filename in ("index.html", "index.json", "xrefmap.yml"):
        if not (site / filename).stat().st_size:
            raise ValueError(f"Empty documentation output: {site / filename}")

    for language in ("en", "ja"):
        guide = site / "docs" / language / "csharp-api" / "getting-started.html"
        count = 0
        for link in Page(guide).links:
            url = urlsplit(link)
            if url.scheme or url.netloc:
                continue
            target = (guide.parent / unquote(url.path)).resolve()
            if not target.is_relative_to(site / "api"):
                continue
            count += 1
            page = Page(target)
            if url.fragment and unquote(url.fragment) not in page.ids:
                raise ValueError(f"{guide}: missing API anchor in {link}")
        if not count:
            raise ValueError(f"{guide}: no local API links")
        print(f"{language}: verified {count} API links", flush=True)


def resolve_commit(ref):
    return subprocess.check_output(
        ["git", "rev-parse", "--verify", "--end-of-options", f"{ref}^{{commit}}"],
        text=True,
    ).strip()


def build_sites(temp, docfx, pull_request):
    if pull_request:
        channels = [(".", "PR", resolve_commit("HEAD"))]
    else:
        stable = json.loads((temp / "latest-release.json").read_text())["tag_name"]
        previews = (json.loads(line) for line in (temp / "releases.jsonl").read_text().splitlines())
        preview = max(previews, key=lambda release: release["published_at"])["tag_name"]
        channels = [
            (".", f"Release {stable}", resolve_commit(f"refs/tags/{stable}")),
            ("pre-release", f"Pre-release {preview}", resolve_commit(f"refs/tags/{preview}")),
            ("main", "Main", resolve_commit("HEAD")),
        ]

    site = temp / "docs-site"
    if site.exists():
        raise FileExistsError(site)
    with tempfile.TemporaryDirectory(dir=temp) as directory:
        staging = Path(directory)
        for index, (mount, label, commit) in enumerate(channels):
            print(f"Building {label}: {commit}", flush=True)
            source = staging / str(index)
            source.mkdir()
            with tempfile.TemporaryFile() as archive:
                subprocess.run(["git", "archive", commit, ".docfx", "Runtime"], stdout=archive, check=True)
                archive.seek(0)
                subprocess.run(["tar", "-xf", "-", "-C", source], stdin=archive, check=True)
            docs = source / ".docfx"
            if not pull_request:
                config_path = docs / "docfx.json"
                config = json.loads(config_path.read_text())
                config["build"]["template"].append("channel-selector")
                config_path.write_text(json.dumps(config), encoding="utf-8")
                template = docs / "channel-selector" / "public"
                template.mkdir(parents=True)
                manifest = "../versions.json" if mount == "." else "../../versions.json"
                (template / "main.js").write_text(
                    f"export default {{ versions: new URL('{manifest}', import.meta.url).href }}\n",
                    encoding="utf-8",
                )

            subprocess.run([docfx, str(docs / "docfx.json")], cwd=temp, check=True)
            output = docs / "_site"
            verify_site(output)
            if not pull_request and manifest not in (output / "public/main.js").read_text():
                raise ValueError(f"{label}: version selector configuration is missing")
            shutil.move(output, site / mount if mount != "." else site)

        if not pull_request:
            versions = [
                {"label": label, "url": "./" if mount == "." else f"{mount}/"}
                for mount, label, _ in channels
            ]
            (site / "versions.json").write_text(json.dumps(versions) + "\n", encoding="utf-8")


if __name__ == "__main__":
    match sys.argv[1:]:
        case ["sdk"]:
            print(sdk_version())
        case ["build"]:
            build_sites(Path(os.environ["RUNNER_TEMP"]).resolve(), os.environ["DOCFX"],
                        os.environ["GITHUB_EVENT_NAME"] == "pull_request")
        case _:
            raise SystemExit("Usage: build_docs.py {sdk|build}")
