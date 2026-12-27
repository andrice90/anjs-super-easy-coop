"""Writes the Unity .meta files of the package. Each GUID comes from the file's path, so prefabs in a game keep their links to
the kit's scripts through every reinstall. Run it after adding a file to unity/com.anj.easycoop."""
import hashlib
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent / "unity" / "com.anj.easycoop"
IMPORTERS = {
    ".cs": "MonoImporter:\n  externalObjects: {}\n  serializedVersion: 2\n  defaultReferences: []\n  executionOrder: 0\n  icon: {instanceID: 0}\n",
    ".asmdef": "AssemblyDefinitionImporter:\n  externalObjects: {}\n",
    ".json": "TextScriptImporter:\n  externalObjects: {}\n",
    ".md": "TextScriptImporter:\n  externalObjects: {}\n",
}
TAIL = "  userData: \n  assetBundleName: \n  assetBundleVariant: \n"


def main():
    wanted = set()
    for path in sorted(ROOT.rglob("*")):
        rel = path.relative_to(ROOT)
        # Unity doesn't look inside folders that end in ~ (the samples).
        if path.suffix == ".meta" or any(part.endswith("~") for part in rel.parts):
            continue
        guid = hashlib.md5(("com.anj.easycoop/" + rel.as_posix()).encode()).hexdigest()
        folder = "folderAsset: yes\n" if path.is_dir() else ""
        kind = IMPORTERS.get("" if path.is_dir() else path.suffix, "DefaultImporter:\n  externalObjects: {}\n")
        if path.name == "package.json":
            kind = "PackageManifestImporter:\n  externalObjects: {}\n"
        meta = path.with_name(path.name + ".meta")
        meta.write_text(f"fileFormatVersion: 2\nguid: {guid}\n{folder}{kind}{TAIL}", newline="\n")
        wanted.add(meta)
    for meta in ROOT.rglob("*.meta"):
        if meta not in wanted:
            meta.unlink()
    print(f"{len(wanted)} .meta files")


if __name__ == "__main__":
    main()
