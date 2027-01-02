"""Post suggestions from one failed format run without executing its artifacts."""

import io
import json
import os
from pathlib import Path
import re
import subprocess
from urllib.parse import urlencode
import zipfile

PATCH_NAME = "dotnet-format.patch"
MAX_PATCH_BYTES = 256 * 1024
MAX_SUGGESTIONS = 30
SOURCE_PATH = re.compile(r"(?:Editor|Ndmf|Runtime)/(?:[\w.-]+/)*[\w.-]+\.cs", re.ASCII)
HUNK = re.compile(r"@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@(?: .*)?")


def api(endpoint, *, paginate=False, payload=None, binary=False):
    command = ["gh", "api", endpoint]
    if paginate:
        command += ["--paginate", "--slurp"]
    if payload is not None:
        command += ["--method", "POST", "--input", "-"]
    output = subprocess.run(
        command, input=json.dumps(payload).encode() if payload is not None else None,
        stdout=subprocess.PIPE, check=True,
    ).stdout
    return output if binary else json.loads(output)


def hunks(patch):
    """Yield only complete unified-diff hunks with their old and new lines."""
    lines = patch.split("\n")
    i = 0
    while i < len(lines):
        match = HUNK.fullmatch(lines[i])
        i += 1
        if not match:
            continue
        old_start, old_count, new_start, new_count = match.groups()
        old_count = int(old_count) if old_count is not None else 1
        new_count = int(new_count) if new_count is not None else 1
        old, new, right = [], [], {}
        while i < len(lines) and (len(old) < old_count or len(new) < new_count):
            prefix, text = lines[i][:1], lines[i][1:]
            if prefix not in (" ", "+", "-", "\\"):
                break
            i += 1
            if prefix in (" ", "-"):
                old.append(text)
            if prefix in (" ", "+"):
                right[int(new_start) + len(new)] = text
                new.append(text)
        if len(old) == old_count and len(new) == new_count:
            yield int(old_start), old, new, right


def suggestions(patch, files):
    # The artifact is untrusted. Only post against lines that GitHub reports in
    # the current PR diff, and require the original text to match those lines.
    positions = {
        file["filename"]: {
            line: text for _, _, _, right in hunks(file.get("patch") or "")
            for line, text in right.items()
        }
        for file in files if SOURCE_PATH.fullmatch(file["filename"])
    }
    posted_lines = set()
    for section in re.split(r"(?m)^diff --git ", patch)[1:]:
        lines = section.split("\n", 4)
        if len(lines) < 5 or not lines[2].startswith("--- "):
            continue
        path = lines[2][4:]
        if path not in positions or lines[3] != "+++ " + path:
            continue
        for start, old, new, _ in hunks(lines[4]):
            replacement = "\n".join(new)
            if not old or not new or old == new or len(old) > 50 or len(new) > 50:
                continue
            if len(replacement) > 4000 or "```" in replacement:
                continue
            if any(ord(char) < 32 and char not in "\t\n" for char in replacement):
                continue
            targets = {(path, start + offset) for offset in range(len(old))}
            if targets & posted_lines or any(
                positions[path].get(start + offset) != text for offset, text in enumerate(old)
            ):
                continue
            comment = {
                "path": path, "side": "RIGHT", "line": start + len(old) - 1,
                "body": "```suggestion\n" + replacement + "\n```",
            }
            if len(old) > 1:
                comment.update(start_line=start, start_side="RIGHT")
            posted_lines.update(targets)
            yield comment


def read_patch(archive):
    if len(archive) > MAX_PATCH_BYTES:
        return None
    with zipfile.ZipFile(io.BytesIO(archive)) as bundle:
        if bundle.namelist() != [PATCH_NAME]:
            return None
        entry = bundle.getinfo(PATCH_NAME)
        if not 0 < entry.file_size <= MAX_PATCH_BYTES:
            return None
        return bundle.read(entry).decode("utf-8")


def matches(pr, run):
    head = pr["head"]
    head_repo = head.get("repo") or {}
    run_repo = run["head_repository"]
    return (
        pr["state"] == "open" and head["sha"] == run["head_sha"]
        and head["ref"] == run["head_branch"] and head_repo.get("id") == run_repo["id"]
    )


def main():
    run = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text())["workflow_run"]
    if (run["event"], run["conclusion"], run["path"]) != (
        "pull_request", "failure", ".github/workflows/dotnet-format.yml"
    ) or not run.get("head_repository"):
        return
    repo = "repos/" + os.environ["GITHUB_REPOSITORY"]
    artifact_name = f"dotnet-format-patch-{run['run_attempt']}"
    query = urlencode({"name": artifact_name})
    artifacts = api(f"{repo}/actions/runs/{run['id']}/artifacts?{query}")["artifacts"]
    if len(artifacts) != 1 or artifacts[0]["expired"] or artifacts[0]["size_in_bytes"] > MAX_PATCH_BYTES:
        print("No usable formatting patch for this run.")
        return

    # workflow_run.pull_requests can be empty for fork-originated runs.
    owner = run["head_repository"]["owner"]["login"]
    query = urlencode({"state": "open", "head": f"{owner}:{run['head_branch']}", "per_page": 100})
    candidates = [pr for page in api(f"{repo}/pulls?{query}", paginate=True)
                  for pr in page if matches(pr, run)]
    if len(candidates) != 1:
        print("No unique open PR at the run's head commit.")
        return
    pr_endpoint = f"{repo}/pulls/{candidates[0]['number']}"
    marker = f"<!-- dotnet-format:{run['id']}:{run['run_attempt']} -->"
    for page in api(f"{pr_endpoint}/reviews?per_page=100", paginate=True):
        if any(review["user"]["login"] == "github-actions[bot]" and marker in (review["body"] or "") for review in page):
            print("Suggestions for this run were already published.")
            return

    archive = api(f"{repo}/actions/artifacts/{artifacts[0]['id']}/zip", binary=True)
    try:
        patch = read_patch(archive)
    except (zipfile.BadZipFile, UnicodeError, RuntimeError, NotImplementedError):
        patch = None
    if not patch:
        print("No usable formatting patch in the artifact.")
        return
    files = [file for page in api(f"{pr_endpoint}/files?per_page=100", paginate=True) for file in page]
    comments = list(suggestions(patch, files))[:MAX_SUGGESTIONS]
    if not comments or not matches(api(pr_endpoint), run):
        print("No inline suggestions applicable to the current PR.")
        return
    api(f"{pr_endpoint}/reviews", payload={
        "commit_id": run["head_sha"], "event": "COMMENT", "comments": comments,
        "body": (
            "Formatting suggestions generated by PR CI. Review the changes before applying. "
            "The full patch is available in the failed run's artifacts.\n\n" + marker
        ),
    })
    print(f"Posted {len(comments)} formatting suggestions.")


if __name__ == "__main__":
    main()
