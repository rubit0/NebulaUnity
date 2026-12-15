"""Stage the development sample in Unity's optional Samples~ directory."""
import json
from pathlib import Path
import tarfile

root = Path(__file__).resolve().parents[1]
source = root / "Assets/Core"
manifest = json.loads((source / "package.json").read_text())
output = root / "Library/Nebula" / f"{manifest['name']}-{manifest['version']}.tgz"
output.parent.mkdir(parents=True, exist_ok=True)
with tarfile.open(output, "w:gz") as archive:
    for path in sorted(source.rglob("*")):
        relative = path.relative_to(source)
        if not path.is_file() or any(part.startswith(".") for part in relative.parts):
            continue
        if relative.as_posix() in ("Samples.meta", "package.json.meta"):
            continue
        if relative.parts[0] == "Samples":
            relative = Path("Samples~", *relative.parts[1:])
        archive.add(path, arcname=f"package/{relative.as_posix()}", recursive=False)
print(output)
