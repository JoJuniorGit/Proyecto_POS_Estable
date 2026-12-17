import io
import json
import re
import sys
import unicodedata

from pypdf import PdfReader


def normalize(text):
    text = unicodedata.normalize("NFKC", text or "")
    return re.sub(r"\s+", " ", text).strip()


def main():
    manifest_path = sys.argv[1]
    with open(manifest_path, "r", encoding="utf-8") as handle:
        manifest = json.load(handle)
    entries = manifest.get("pdfs", manifest if isinstance(manifest, list) else [])
    results = []
    for entry in entries:
        path = entry["path"]
        expected = entry.get("expected", {})
        raw = open(path, "rb").read()
        result = {
            "id": entry.get("id"),
            "file": entry.get("file") or path,
            "path": path,
            "sizeBytes": len(raw),
            "pdfHeader": raw[:5] == b"%PDF-",
            "checks": {},
            "errors": [],
        }
        try:
            reader = PdfReader(io.BytesIO(raw))
            pages = [page.extract_text() or "" for page in reader.pages]
            text = normalize("\n".join(pages))
            result["pages"] = len(pages)
            result["textLength"] = len(text)
            result["textPreview"] = text[:1400]
            checks = result["checks"]
            checks["pages>=1"] = len(pages) >= 1
            low = text.lower()
            for keyword in expected.get("keywords", []):
                checks[f"keyword:{keyword}"] = keyword.lower() in low
            date_matches = re.findall(r"\b\d{2}/\d{2}/\d{4}\b", text)
            result["dateMatches"] = date_matches[:8]
            checks["es-VE dd/MM/yyyy date"] = len(date_matches) > 0
            money_matches = re.findall(r"\d{1,3}(?:\.\d{3})*,\d{2}", text)
            result["moneyMatches"] = money_matches[:10]
            checks["es-VE money amount"] = len(money_matches) > 0
            for banned in ("NaN", "undefined", "null"):
                found = re.search(r"\b" + banned + r"\b", text)
                checks[f"no {banned}"] = found is None
                if found:
                    result["errors"].append(f"found forbidden token {banned}")
        except Exception as exc:  # noqa: BLE001
            result["errors"].append(f"parse error: {exc}")
        result["passed"] = bool(result["pdfHeader"]) and bool(result["checks"]) and all(result["checks"].values()) and not result["errors"]
        results.append(result)
    output = {"results": results, "passed": bool(results) and all(item["passed"] for item in results)}
    print(json.dumps(output, ensure_ascii=False, indent=2))
    return 0 if output["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
