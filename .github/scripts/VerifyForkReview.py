"""Verify an untrusted review signal against current GitHub API state."""

import io
import json
import os
import re
import subprocess
import zipfile


def api(endpoint, *options):
    return subprocess.check_output(["gh", "api", *options, endpoint])


def verify():
    env = os.environ
    repo = f"repos/{env['GITHUB_REPOSITORY']}"
    run = env["SIGNAL_RUN"]
    artifacts = json.loads(api(f"{repo}/actions/runs/{run}/artifacts?name=fork-unity-review"))
    entries = artifacts["artifacts"]
    if len(entries) != 1 or entries[0]["expired"] or entries[0]["size_in_bytes"] > 4096:
        raise ValueError("Missing or unexpected review artifact")

    artifact = int(entries[0]["id"])
    with zipfile.ZipFile(io.BytesIO(api(f"{repo}/actions/artifacts/{artifact}/zip"))) as archive:
        files = archive.infolist()
        if len(files) != 1 or files[0].filename != "review.txt" or files[0].file_size > 64:
            raise ValueError("Unexpected review artifact contents")
        with archive.open(files[0]) as payload:
            match = re.fullmatch(rb"([1-9][0-9]{0,17}) ([1-9][0-9]{0,17})\n", payload.read(65))
        if not match:
            raise ValueError("Invalid review identifiers")
    pr, review = map(int, match.groups())

    endpoint = f"{repo}/pulls/{pr}"
    pages = json.loads(api(f"{endpoint}/reviews?per_page=100", "--paginate", "--slurp"))
    owner = int(env["OWNER_ID"])
    latest = max(
        (r for page in pages for r in page
         if (r.get("user") or {}).get("id") == owner
         and r["state"] in {"APPROVED", "CHANGES_REQUESTED", "DISMISSED"}),
        key=lambda r: (r["submitted_at"], r["id"]),
        default=None,
    )
    pull = json.loads(api(endpoint))
    head = pull["head"]
    source = head["repo"] or {}
    base_id = int(env["BASE_REPO_ID"])
    if not (
        pull["state"] == "open" and not pull["draft"]
        and pull["base"]["ref"] == env["DEFAULT_BRANCH"] and pull["base"]["repo"]["id"] == base_id
        and source.get("id") == int(env["HEAD_REPO_ID"]) != base_id
        and latest and latest["id"] == review and latest["state"] == "APPROVED"
        and latest["submitted_at"] <= env["SIGNAL_CREATED_AT"]
        and latest["commit_id"] == head["sha"]
        and re.fullmatch("[0-9a-f]{40}", head["sha"])
        and re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", source["full_name"])
    ):
        raise ValueError("No matching owner approval for the current fork PR head")
    with open(env["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print(f"commit={head['sha']}", f"repository={source['full_name']}", sep="\n", file=output)


if __name__ == "__main__":
    verify()
