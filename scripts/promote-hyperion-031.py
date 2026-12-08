"""Verify the published immutable Hyperion 0.3.1 candidate before retrying promotion."""
import hashlib
import json
import os
import pathlib
import sys
import urllib.request

REPO = "psewdon1m-exocortex/hyperion"
RELEASE = "hyperion-v0.3.1"
SHA = "d02feb77dbd8b897e01d7bd146ec508cea3a62fb"
RUN = 48014361693
RUN_SOURCE = "82c0df783f6c65a46a3264c1b53ab7e3bdf295cd"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def api(route):
    req = urllib.request.Request(
        f"https://api.github.com/repos/{REPO}{route}",
        headers={"Accept": "application/vnd.github+json", "Authorization": "Bearer " + os.environ["GH_TOKEN"],
                 "X-GitHub-Api-Version": "2022-11-28", "User-Agent": "hyperion-031-promotion"},
    )
    with urllib.request.urlopen(req, timeout=25) as body:
        return json.load(body)


def public_bytes(asset, directory):
    name = asset["name"]
    require(pathlib.PurePath(name).name == name and "\\" not in name, "Unexpected asset name")
    url = f"https://github.com/{REPO}/releases/download/{RELEASE}/{name}"
    require(asset["browser_download_url"] == url and asset["state"] == "uploaded", "Unexpected public asset URL")
    request = urllib.request.Request(url, headers={"User-Agent": "hyperion-031-anonymous-asset-verifier"})
    count = 0
    digest = hashlib.sha256()
    with urllib.request.urlopen(request, timeout=35) as response, (directory / name).open("xb") as output:
        require(response.status == 200 and response.url.startswith("https://"), "Public unsigned request failed")
        while chunk := response.read(1024 * 1024):
            count += len(chunk)
            require(count <= asset["size"], "Anonymously downloaded asset exceeds its expected size")
            digest.update(chunk)
            output.write(chunk)
    require(count == asset["size"] and "sha256:" + digest.hexdigest() == asset["digest"],
            f"Anonymously downloaded bytes differ for {name}")


def verify(index, target):
    require(os.environ["GITHUB_REPOSITORY"] == REPO
            and os.environ["GITHUB_REF"] == "refs/heads/release-promotion/hyperion-031-d02feb7",
            "Unexpected promotion authority")
    previous = api(f"/actions/runs/{RUN}")
    require(previous["status"] == "completed" and previous["head_sha"] == RUN_SOURCE
            and previous["path"].split("@", 1)[0] == ".github/workflows/hyperion-exact-031-publisher.yml",
            "Original publisher provenance changed")
    jobs = api(f"/actions/runs/{RUN}/jobs")["jobs"]
    require(len(jobs) == 1 and jobs[0]["name"] == "publish", "Unexpected publisher job inventory")
    steps = {item["name"]: item["conclusion"] for item in jobs[0]["steps"]}
    required = (
        "Execute the source-bound Part 12 gate before signing",
        "Verify exact signed EXE, MSI, portable and legacy profile qualification",
        "Sign the verified exact manifest bytes with the protected incumbent key",
        "Stage the exact qualified bytes as a prerelease",
        "Verify anonymously downloaded bytes and finish Part 12",
        "Attach and independently check the final report",
    )
    require(all(steps.get(name) == "success" for name in required), "Original exact publisher qualification did not pass")
    require({name for name, state in steps.items() if state == "failure"}
            == {"Promote only the verified immutable candidate to stable latest"},
            "The original failure was not confined to promotion")

    receipt = json.loads(index.read_bytes())
    require(receipt["tag"] == RELEASE and receipt["revision"] == SHA and receipt["prerelease"] is True,
            "Expected exact reviewed prerelease catalog")
    latest = api("/releases/latest")["tag_name"]
    require(latest in ("hyperion-v0.3.0", RELEASE), "Another release was made latest")
    release = api(f"/releases/tags/{RELEASE}")
    target_ref = api(f"/git/ref/tags/{RELEASE}")["object"]
    require(release["id"] == 473396838 and release["tag_name"] == RELEASE and release["draft"] is False
            and (release["prerelease"] is True or latest == RELEASE)
            and target_ref == {"sha": SHA, "type": "commit", "url": f"https://api.github.com/repos/{REPO}/git/commits/{SHA}"},
            "Public release identity changed")
    assets = {item["name"]: item for item in release["assets"]}
    pinned = {item["name"]: item for item in receipt["assets"]}
    require(len(assets) == len(pinned) == 12 and assets.keys() == pinned.keys(), "Exact public asset inventory changed")
    target.mkdir()
    for name, asset in assets.items():
        require(all(asset[field] == pinned[name][field] for field in ("size", "digest")), "Previously accepted digests changed")
        public_bytes(asset, target)

    policy = json.loads((target / "known-problems-report.json").read_bytes())
    require(policy["revision"] == SHA and policy["release_tag"] == RELEASE and policy["phase"] == "final"
            and policy["release_qualification"] is True and len(policy["checks"]) == 117
            and all(item["status"] in ("PASS", "N/A") and item["deferred"] is False for item in policy["checks"]),
            "The unsigned download did not produce the exact final qualification report")
    print("PASS original publisher qualification and 12 exact anonymous assets")


if __name__ == "__main__":
    verify(pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2]))
