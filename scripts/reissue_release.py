#!/usr/bin/env python3
"""Replace a mutable release after its new installers have been verified."""
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

from release import ROOT, api, check_versions, digest, expected_assets, find_release, tag_commit


def patch(endpoint, **fields):
    subprocess.run(
        ["gh", "api", "--method", "PATCH", endpoint, "--input", "-", "--silent"],
        input=json.dumps(fields), text=True, check=True,
    )


def delete(endpoint):
    subprocess.run(["gh", "api", "--method", "DELETE", endpoint, "--silent"], check=True)


def move_tag(tag, current, target):
    ref = f"refs/tags/{tag}"
    subprocess.run([
        "git", "-c", "credential.helper=", "-c", "credential.helper=!gh auth git-credential",
        "push", f"--force-with-lease={ref}:{current}", "origin", f"{target}:{ref}",
    ], check=True)


def require_assets(assets, expected):
    for name, sha in expected.items():
        if name not in assets or assets[name]["digest"] != "sha256:" + sha:
            raise ValueError("GitHub asset digest mismatch: " + name)


def reissue(directory, environment):
    if environment["GITHUB_EVENT_NAME"] != "workflow_dispatch" or environment["GITHUB_REF"] != "refs/heads/main":
        raise ValueError("Reissues require a manual dispatch from main")
    repo, target, source = (environment[k] for k in ("GITHUB_REPOSITORY", "GITHUB_SHA", "REISSUE_FROM"))
    if not re.fullmatch("[0-9a-f]{40}", source) or source == target:
        raise ValueError("Specify the distinct, full SHA of the published tag")
    subprocess.run(["git", "merge-base", "--is-ancestor", source, target], check=True)
    version = check_versions()
    tag = "v" + version
    notes = (ROOT / f"releases/{tag}.md").read_text(encoding="utf-8")
    if not notes.strip():
        raise ValueError("Release notes are required")
    names = expected_assets(version) + ["SHA256SUMS"]
    if {path.name for path in directory.iterdir()} != set(names):
        raise ValueError("The replacement asset set is incomplete")
    old = find_release(repo, tag)
    if (not old or old["draft"] or old["prerelease"] or old["immutable"]
            or tag_commit(repo, tag) != source):
        raise ValueError("The mutable published release no longer matches the requested tag")
    if api(f"repos/{repo}/releases/latest")["id"] != old["id"]:
        raise ValueError("Only the latest release can be reissued")
    prior = {asset["name"]: asset for asset in old["assets"]}
    if set(prior) != set(names):
        raise ValueError("Unexpected assets on the release")

    endpoint = f"repos/{repo}/releases/{old['id']}"
    asset_endpoint = f"repos/{repo}/releases/assets"
    suffix = f"-{environment['GITHUB_RUN_ID']}-{environment['GITHUB_RUN_ATTEMPT']}"
    staged_names = {name: f"pending{suffix}-{name}" for name in names}
    expected = {name: digest(directory / name) for name in names}
    staged = {}
    hidden = False
    tag_moved = False
    published = False
    try:
        with tempfile.TemporaryDirectory() as tmp:
            uploads = []
            for name, staged_name in staged_names.items():
                path = Path(tmp) / staged_name
                shutil.copyfile(directory / name, path)
                uploads.append(str(path))
            subprocess.run(["gh", "release", "upload", tag, *uploads, "--repo", repo], check=True)
        current = find_release(repo, tag)
        if not current or current["id"] != old["id"] or tag_commit(repo, tag) != source:
            raise ValueError("The release or tag changed while uploading")
        assets = {asset["name"]: asset for asset in current["assets"]}
        require_assets(assets, {staged_names[name]: sha for name, sha in expected.items()})
        staged = {name: assets[staged_names[name]]["id"] for name in names}

        patch(endpoint, draft=True)
        hidden = True
        for name, asset in prior.items():
            patch(f"{asset_endpoint}/{asset['id']}", name=f"previous{suffix}-{name}")
        for name, asset_id in staged.items():
            patch(f"{asset_endpoint}/{asset_id}", name=name)
        current = find_release(repo, tag)
        require_assets({asset["name"]: asset for asset in current["assets"]}, expected)
        move_tag(tag, source, target)
        tag_moved = True
        patch(endpoint, target_commitish=target, body=notes, draft=False, make_latest="true")
        published = True
        for asset in prior.values():
            delete(f"{asset_endpoint}/{asset['id']}")
        final = find_release(repo, tag)
        assets = {asset["name"]: asset for asset in final["assets"]}
        require_assets(assets, expected)
        if final["draft"] or set(assets) != set(names) or tag_commit(repo, tag) != target:
            raise ValueError("The reissued release failed verification")
        print("Reissued " + final["html_url"])
    except Exception:
        if not published:
            current = find_release(repo, tag)
            if current and current["id"] == old["id"]:
                next_ids = set(staged.values())
                for asset in current["assets"]:
                    if asset["id"] in next_ids or asset["name"].startswith(f"pending{suffix}-"):
                        delete(f"{asset_endpoint}/{asset['id']}")
                if hidden:
                    for name, asset in prior.items():
                        patch(f"{asset_endpoint}/{asset['id']}", name=name)
                    if tag_moved:
                        move_tag(tag, target, source)
                    patch(endpoint, target_commitish=old["target_commitish"], body=old["body"],
                          draft=False, make_latest="true")
        raise


if __name__ == "__main__":
    reissue(Path(sys.argv[1]), os.environ)
