"""Bind one exact Hyperion candidate, GitHub test receipts and Windows release inputs."""
import hashlib
import json
import os
import pathlib
import sys
import urllib.error
import urllib.parse
import urllib.request

REPOSITORY = "psewdon1m-exocortex/hyperion"
SOURCE = "883390fe0232223a6f5db78a81977683e6af5bd5"
DRAFT = 505666037
DRAFT_TAG = "qualification/hyperion-0323-883390f-native"
RELEASE_TAG = "hyperion-v0.3.23"
MSI_HASH = "277b7d00ed4847d6be4ce442621ca5ea33af809f976c327a8378764083e6327c"
ZIP_HASH = "0e104560a94386168961291553e2fe3a456b5a4ff03c286ee18ac4363508bfd0"
EXE_HASH = "f57cb8547968a5655bb1660ea39d9498ccc129c2626b874dc0ccd53c5e3b556a"
CERTIFICATE = "ADB2CD23F8CC8F90A8E221BC9E5EE0F6340BB92B"
RUNS = {
    53010417812: ("2a15927bd1c0639ccbf63141ae52534547cb3920", "push", ".github/workflows/hyperion-0323-focused-regression.yml"),
    53010128958: (SOURCE, "pull_request", ".github/workflows/ci.yml"),
    53011072995: ("4776c5d31a562d9fa18fa87c77cece0fe4e36d61", "push", ".github/workflows/hyperion-0323-native-msi.yml"),
}

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *_args, **_kwargs):
        return None

def check(condition, message):
    if not condition:
        raise ValueError(message)

def read_json(path):
    return json.loads(path.read_bytes())

def request(route, accept="application/vnd.github+json"):
    return urllib.request.Request(
        f"https://api.github.com/repos/{REPOSITORY}{route}",
        headers={"Authorization": "Bearer " + os.environ["QUALIFICATION_GITHUB_TOKEN"],
                 "Accept": accept, "User-Agent": "hyperion-exact-publisher", "X-GitHub-Api-Version": "2022-11-28"},
    )

def api(route):
    with urllib.request.build_opener(NoRedirect).open(request(route), timeout=25) as response:
        return json.load(response)

def download(asset, target):
    opener = urllib.request.build_opener(NoRedirect)
    try:
        response = opener.open(request(f"/releases/assets/{asset['id']}", "application/octet-stream"), timeout=35)
    except urllib.error.HTTPError as error:
        if error.code not in (301, 302, 303, 307, 308):
            raise
        location = error.headers.get("Location", "")
        result = urllib.parse.urlparse(location)
        check(result.scheme == "https" and result.hostname in ("release-assets.githubusercontent.com", "objects.githubusercontent.com"),
              "An unexpected release storage endpoint was returned")
        response = urllib.request.urlopen(urllib.request.Request(location, headers={"User-Agent": "hyperion-exact-publisher"}), timeout=45)
    digest = hashlib.sha256()
    length = 0
    with response, target.open("xb") as stream:
        while chunk := response.read(1024 * 1024):
            length += len(chunk)
            check(length <= asset["size"], "Draft asset exceeded its pinned byte count")
            digest.update(chunk)
            stream.write(chunk)
    check(length == asset["size"] and digest.hexdigest() == asset["sha256"], "Draft asset bytes differ from the qualified identity")

def require_successful_runs():
    for run, (revision, event, workflow) in RUNS.items():
        row = api(f"/actions/runs/{run}")
        check(row["head_sha"] == revision and row["event"] == event
              and row["status"] == "completed" and row["conclusion"] == "success"
              and row["path"].split("@", 1)[0] == workflow
              and row["repository"]["full_name"] == REPOSITORY,
              f"Exact required CI {run} did not succeed")

def transfer(index_path, destination):
    check(os.environ["GITHUB_REPOSITORY"] == REPOSITORY
          and os.environ["GITHUB_REF"] == "refs/heads/codex/hyperion0323-publisher-883390f"
          and os.environ["GITHUB_EVENT_NAME"] == "push", "Unexpected publisher authority")
    require_successful_runs()
    index = read_json(index_path)
    check(index["draftId"] == DRAFT and index["source"] == SOURCE and index["releaseTag"] == RELEASE_TAG, "Invalid draft binding")
    draft = api(f"/releases/{DRAFT}")
    check(draft["draft"] and draft["prerelease"] and draft["tag_name"] == DRAFT_TAG and draft["target_commitish"] == SOURCE,
          "Current draft metadata changed")
    names = {entry["name"] for entry in index["assets"]}
    check(len(names) == len(index["assets"]) == 9 and {entry["name"] for entry in draft["assets"]} == names,
          "An unexpected draft asset is present or missing")
    remote = {entry["name"]: entry for entry in draft["assets"]}
    destination.mkdir()
    for local in index["assets"]:
        entry = remote[local["name"]]
        check(pathlib.PurePath(local["name"]).name == local["name"] and "\\" not in local["name"]
              and entry["id"] == local["id"] and entry["digest"] == "sha256:" + local["sha256"] and entry["size"] == local["size"]
              and entry["state"] == "uploaded", "Draft publication identity mismatch")
        download(local, destination / local["name"])

def qualify(receipts, output, production_signing):
    baseline = read_json(receipts / "install" / "native-msi-result.json")
    applied = read_json(receipts / "install" / "product-apply-result.json")
    legacy = read_json(receipts / "legacy" / "migration-result.json")
    portable = read_json(receipts / "portable" / "portable-apply-result.json")
    for variant in ("install", "portable"):
        pause = read_json(receipts / variant / "delay-pause-result.json")
        check(pause["status"] == "PASS" and pause["sha256"].lower() == EXE_HASH
              and pause["pauseCount"] == 2 and pause["retryWarnings"] == 0
              and pause["delay"] == 3600 and pause["unchanged"] is True,
              "The exact signed executable must pass the active pause scenario")
    expected_msi_status = {"fresh-candidate": 0, "remove-fresh-candidate": 0, "baseline-install": 0,
                           "candidate-upgrade": 0, "predecessor-refused": 1603, "candidate-uninstall": 0}
    install_accepted = (baseline["source"] == SOURCE and baseline["status"] == "PASS_NATIVE_MSI_SCOPE"
                        and baseline["candidateMsiSha256"] == MSI_HASH and baseline["candidateExeSha256"] == EXE_HASH
                        and baseline["authenticode"] == CERTIFICATE and baseline["standardUser"] is True
                        and baseline["preservedProfileFiles"] == 24
                        and baseline["installUpgradeDowngradeAndUninstall"] == expected_msi_status)
    update_accepted = (applied["source"] == SOURCE and applied["status"] == "PASS_NATIVE_INSTALLED_APPLY_SCOPE"
                       and applied["candidateMsiSha256"] == MSI_HASH and applied["installedCandidateSha256"] == EXE_HASH
                       and applied["journalPhase"] == "healthy" and applied["originalProfileFiles"] == 24
                       and applied["independentHealthAcknowledgement"] is True and applied["reopenedTitle"].startswith("Hyperion"))
    migration_accepted = (legacy["candidate"] == SOURCE and legacy["status"] == "PASS" and legacy["candidateMsiSha256"] == MSI_HASH
                          and legacy["installedExeSha256"] == EXE_HASH and legacy["syntheticProfiles"] == 12
                          and legacy["sqliteRenamedAndBytePreserved"] is True and legacy["dpapiReadable"] is True
                          and legacy["originalLegacyTreePreserved"] is True and legacy["legacyFenceExit"] == 1)
    portable_accepted = (portable["source"] == SOURCE and portable["status"] == "PASS_NATIVE_PORTABLE_APPLY_SCOPE"
                         and portable["candidateZipSha256"] == ZIP_HASH and portable["installedCandidateSha256"] == EXE_HASH
                         and portable["previousPayloadRetained"] is True and portable["healthAcknowledged"] is True
                         and portable["originalProfileFiles"] == 24 and portable["reopenedTitle"].startswith("Hyperion"))
    check(install_accepted and update_accepted and migration_accepted and portable_accepted,
          "Exact native MSI, installed update, portable update and legacy profile gates must pass")
    output.write_text(json.dumps({
        "schema": "exocortex.hyperion.windows-release-readiness.v1",
        "source_revision": SOURCE, "native_install_accepted": install_accepted,
        "installed_update_accepted": update_accepted, "profile_migration_accepted": migration_accepted,
        "portable_update_accepted": portable_accepted, "production_signing_accepted": production_signing,
        "accepted_artifacts": {"msi_sha256": MSI_HASH, "zip_sha256": ZIP_HASH, "executable_sha256": EXE_HASH},
        "qa_workflows": sorted(RUNS),
        "scope": "Exact hosted Windows evidence and qualified publisher signatures. Production activation was not performed.",
    }, indent=2) + "\n", encoding="utf-8")

if __name__ == "__main__":
    if sys.argv[1] == "transfer" and len(sys.argv) == 4:
        transfer(pathlib.Path(sys.argv[2]), pathlib.Path(sys.argv[3]))
    elif sys.argv[1] in ("native", "accepted") and len(sys.argv) == 4:
        qualify(pathlib.Path(sys.argv[2]), pathlib.Path(sys.argv[3]), sys.argv[1] == "accepted")
    else:
        sys.exit("Invalid qualification operation")
