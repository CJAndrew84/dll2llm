"""Integration regression: build a synthetic DLL and verify byte-bounded Git output.
Run from the repository root with Python 3, Git and .NET 10 SDK.
"""
import pathlib
import re
import subprocess
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[1]
LIMIT = 16 * 1024

def run(*args, cwd=ROOT, check=True):
    return subprocess.run(args, cwd=cwd, check=check, text=True,
                          encoding="utf-8", stdout=subprocess.PIPE, stderr=subprocess.STDOUT)

def main():
    with tempfile.TemporaryDirectory() as tmp:
        root = pathlib.Path(tmp)
        fixture = root / "fixture"
        fixture.mkdir()
        (fixture / "Fixture.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            '<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>',
            encoding="utf-8")
        names = [f"Alpha{i:04d}" for i in range(500)]
        (fixture / "Types.cs").write_text(
            "namespace Fixture;\n" + "\n".join(f"public class {n} {{}}" for n in names)
            + "\npublic class Huge {}\n", encoding="utf-8")
        huge = "😀漢é" * 10000
        xml = fixture / "fixture-doc.xml"
        xml.write_text('<doc><members><member name="T:Fixture.Huge"><summary>'
                       + huge + '</summary></member></members></doc>', encoding="utf-8")
        run("dotnet", "build", str(fixture / "Fixture.csproj"), "-c", "Release")
        run("dotnet", "build", str(ROOT / "dll2llm.csproj"), "-c", "Release")
        generator = ROOT / "bin/Release/net10.0/dll2llm.dll"
        assembly = fixture / "bin/Release/net10.0/Fixture.dll"
        repo = root / "repo"
        repo.mkdir()
        output = repo / "skill"
        run("git", "init", "-q", cwd=repo)
        (repo / ".gitattributes").write_text("*.md filter=lfs diff=lfs merge=lfs -text\n", encoding="utf-8")
        run("dotnet", str(generator), str(assembly), "--xml", str(xml),
            "--output", str(output), "--max-file-kib", "16")
        files = sorted(p for p in output.rglob("*") if p.is_file())
        assert files
        for path in files:
            data = path.read_bytes()
            assert len(data) <= LIMIT, (path, len(data))
            assert not data.startswith(b"\xef\xbb\xbf")
            data.decode("utf-8", errors="strict")
        topics = sorted(output.glob("topic-*.md"))
        all_topics = "".join(p.read_text(encoding="utf-8") for p in topics)
        for name in names:
            assert all_topics.count(f"Full Name: Fixture.{name}\n") == 1, name
        assert sum(p.read_text(encoding="utf-8").count("😀") for p in topics) == 10000
        assert sum(p.read_text(encoding="utf-8").count("漢") for p in topics) == 10000
        assert sum(p.read_text(encoding="utf-8").count("é") for p in topics) == 10000
        for p in topics:
            assert len(re.findall(r"^Full Name:", p.read_text(encoding="utf-8"), re.M)) <= 50
        indexes = sorted(output.glob("INDEX*.md"))
        assert len(indexes) > 1
        index_text = "\n".join(p.read_text(encoding="utf-8") for p in indexes)
        for name in names:
            assert f"| Fixture.{name} |" in index_text
        assert index_text.count("| Fixture.Huge |") > 1
        for p in indexes:
            for link in re.findall(r"\]\(([^)]+\.md)\)", p.read_text(encoding="utf-8")):
                assert (output / link).is_file(), link
        attr = run("git", "check-attr", "filter", "--", "skill/INDEX.md", cwd=repo).stdout
        assert "filter: unset" in attr, attr
        run("git", "add", "skill", cwd=repo)
        staged = run("git", "show", ":skill/INDEX.md", cwd=repo).stdout
        assert staged.startswith("# API Index"), staged[:100]
        bad = run("dotnet", str(generator), str(assembly), "--max-file-kib", "1025", check=False)
        assert bad.returncode != 0
        print("PASS: UTF-8 limits, type preservation, index pagination, links and ordinary Git staging.")

if __name__ == "__main__":
    main()
