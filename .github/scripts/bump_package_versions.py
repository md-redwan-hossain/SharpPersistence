import json
import os
import re
import subprocess
from pathlib import Path

from gh_cli import gh, gh_run

PACKABLE_PROJECTS = [
    "EntityWarden.Abstractions",
    "EntityWarden",
    "EntityWarden.PostgreSql",
    "EntityWarden.Oracle",
    "EntityWarden.EfCore",
    "EntityWarden.EfCore.PostgreSql",
    "EntityWarden.EfCore.Oracle",
    "EntityWarden.Cli",
]

ALL_SRC_PROJECTS = [
    "EntityWarden.Abstractions.Generators",
    "EntityWarden.Abstractions.CodeFixes",
    "EntityWarden.Abstractions",
    "EntityWarden.Generators",
    "EntityWarden.CodeFixes",
    "EntityWarden",
    "EntityWarden.PostgreSql",
    "EntityWarden.Oracle",
    "EntityWarden.EfCore",
    "EntityWarden.EfCore.PostgreSql",
    "EntityWarden.EfCore.Oracle",
    "EntityWarden.Cli",
]


def set_projects(value: list[str]) -> None:
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as out:
        out.write(f"projects={json.dumps(value)}\n")


def package_versions_from_diff(diff: str, prefix: str) -> set[tuple[str, str]]:
    pkg_re = re.compile(
        r'<PackageVersion\s+(?:Include|Update)="([^"]+)"\s+Version="([^"]+)"',
        re.IGNORECASE,
    )
    found: set[tuple[str, str]] = set()
    for line in diff.splitlines():
        if not line.startswith(prefix) or line.startswith(prefix * 3):
            continue
        match = pkg_re.search(line[1:])
        if match:
            found.add((match.group(1), match.group(2)))
    return found


def project_consumes_package(csproj_content: str, package_name: str) -> bool:
    pattern = rf'<PackageReference\s+Include="{re.escape(package_name)}"'
    return re.search(pattern, csproj_content, re.IGNORECASE) is not None


def main() -> None:
    set_projects([])

    last_commit = gh("git log -1 --pretty=%B").strip()
    if "chore: auto-bump nuget package versions" in last_commit:
        print("Already bumped. Skipping.")
        return

    gh_run("git fetch origin main")
    diff = gh("git diff origin/main...HEAD -- Directory.Packages.props")

    added = package_versions_from_diff(diff, "+")
    removed = package_versions_from_diff(diff, "-")
    changed = added - removed

    updated_pkgs: set[str] = {name for name, _version in changed}
    print(f"Updated packages: {updated_pkgs}")
    if not updated_pkgs:
        print("No PackageVersion Version changes detected.")
        return

    any_src_consumes = False
    for proj in ALL_SRC_PROJECTS:
        csproj_path = Path(f"src/{proj}/{proj}.csproj")
        if csproj_path.exists():
            content = csproj_path.read_text(encoding="utf-8")
            if any(project_consumes_package(content, pkg) for pkg in updated_pkgs):
                any_src_consumes = True
                break

    if not any_src_consumes:
        print("No src projects consume the updated dependencies.")
        return

    props_path = Path("Directory.Build.props")
    props_content = props_path.read_text(encoding="utf-8")
    version_pattern = re.compile(r"(<Version>\d+\.\d+\.)(\d+)(</Version>)")
    match = version_pattern.search(props_content)
    if match is None:
        raise RuntimeError("Could not find <Version> in Directory.Build.props")

    new_version_tag = f"{match.group(1)}{int(match.group(2)) + 1}{match.group(3)}"
    props_path.write_text(version_pattern.sub(new_version_tag, props_content, count=1), encoding="utf-8")
    print(f"Lockstep bumped Directory.Build.props to {new_version_tag}")

    subprocess.run(["dotnet", "restore", "--force-evaluate"], check=True)

    gh_run("git config user.name 'github-actions[bot]'")
    gh_run("git config user.email '41898282+github-actions[bot]@users.noreply.github.com'")
    gh_run("git add Directory.Build.props src/ 'Tests/**/packages.lock.json'")
    gh_run('git commit -m "chore: auto-bump nuget package versions"')
    gh_run("git push")

    set_projects(PACKABLE_PROJECTS)


if __name__ == "__main__":
    main()
