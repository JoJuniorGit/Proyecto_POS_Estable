#!/usr/bin/env python3
# 8.9-L5: Gate de cobertura por capa (politica Rev 8.2 / coding-guidelines.md):
#   Cobertura minima >= 70% en capas criticas de dominio (Sales.Module, Inventory.Module, Core).
# 8.26-E4 (decision): el gate computa la tasa de DOMINIO sobre el reporte cobertura, excluyendo
# el scaffolding generado por dotnet-ef (*.Migrations.*): ese codigo se verifica por EJECUCION
# real via smoke MigratedSchema / MigrateAsync, no aporta senial de cobertura de dominio.
# Baselines 8.26-E4 medidos sobre codigo de dominio (con los tests de convergencia nuevos):
#   * Core            >= 0.70 (enforced, politica cumplida)
#   * Sales.Module    >= 0.80 (baseline ~0.85 - margen 5pp)
#   * Inventory.Module>= 0.72 (baseline ~0.76 - margen 4pp)
# Estos umbrales reemplazan los anti-regresion 0.19/0.14 de Rev 8.11 (deuda hacia 0.70 saldada).
# Si una capa baja del minimo, el pipeline falla y se reporta el gap hacia el objetivo.
import os
import sys
import xml.etree.ElementTree as ET


# Exclusiones fuera de TARGETS (no forman parte del dominio .NET medido en coverage.runsettings):
#   * UpdaterService: binario CLI/self-updater independiente (UpdaterService.csproj), fuera de
#     las capas de dominio POS; su contrato se verifica mediante pruebas dedicadas
#     (UpdaterSecurityIntegrationTests, Lote3SecurityUpdaterAndCleanupTests, UpdaterSignatureTests).
#   * Scripts PowerShell (scripts/*, installer/*, tests/*.ps1): no son ensamblados CLR y no los
#     instrumenta XPlat Code Coverage / Coverlet; se validan por analisis sintactico/estructural
#     (p. ej. tests/Test-InstallerIdempotency.ps1 en CI) y pruebas operativas dedicadas.
TARGETS = {
    "Core": 0.70,
    "Sales.Module": 0.80,
    "Inventory.Module": 0.72,
}
GAP_TARGET = 0.70
EXCLUDED_NAMESPACE = ".Migrations."


def resolve_report_files(paths):
    """Expande rutas de archivos o directorios (buscando coverage.cobertura.xml recursivamente)."""
    if isinstance(paths, (str, os.PathLike)):
        raw_inputs = [paths]
    else:
        raw_inputs = list(paths)

    resolved = []
    seen = set()
    for raw in raw_inputs:
        path = os.fspath(raw)
        if os.path.isdir(path):
            matches = []
            for root_dir, _dirs, files in os.walk(path):
                for fname in files:
                    if fname == "coverage.cobertura.xml":
                        matches.append(os.path.join(root_dir, fname))
            for match in sorted(matches):
                norm = os.path.normcase(os.path.abspath(match))
                if norm not in seen:
                    seen.add(norm)
                    resolved.append(match)
        else:
            norm = os.path.normcase(os.path.abspath(path))
            if norm not in seen:
                seen.add(norm)
                resolved.append(path)
    return resolved


def parse_domain_line_rates(paths):
    """Tasa de lineas por paquete agregada sobre uno o mas XML, ignorando *.Migrations.*."""
    report_files = resolve_report_files(paths)
    module_lines = {}
    for report_path in report_files:
        tree = ET.parse(report_path)
        root = tree.getroot()
        for pkg in root.iter("package"):
            mod = (pkg.get("name") or "").split(",")[0]
            if mod not in TARGETS:
                continue
            lines_map = module_lines.setdefault(mod, {})
            for cls in pkg.iter("class"):
                cls_name = cls.get("name", "")
                if EXCLUDED_NAMESPACE in cls_name:
                    continue
                cls_filename = cls.get("filename", "")
                for line in cls.findall("lines/line"):
                    key = (cls_name, cls_filename, line.get("number", ""))
                    hit = int(line.get("hits", "0")) > 0
                    if key not in lines_map or hit:
                        lines_map[key] = hit

    return {
        mod: (sum(1 for hit in lines_map.values() if hit) / len(lines_map)) if lines_map else 0.0
        for mod, lines_map in module_lines.items()
    }


def main():
    if len(sys.argv) < 2:
        print("usage: check-coverage.py <coverage.cobertura.xml|dir> [...]", file=sys.stderr)
        return 2

    raw_paths = sys.argv[1:]
    missing_paths = [p for p in raw_paths if not os.path.exists(p)]
    if missing_paths:
        print(f"::error::Ruta(s) de cobertura no encontrada(s): {', '.join(missing_paths)}")
        return 1

    report_files = resolve_report_files(raw_paths)
    if not report_files:
        print("::error::No se encontraron archivos coverage.cobertura.xml en las rutas indicadas.")
        return 1

    rates = parse_domain_line_rates(report_files)

    missing = [name for name in TARGETS if name not in rates]
    if missing:
        print(f"::error::Capa(s) sin medir en el reporte: {', '.join(missing)}")
        return 1

    failed = False
    print("Cobertura de dominio por capa (line-rate, excluye *.Migrations.*):")
    for name, min_rate in TARGETS.items():
        rate = rates[name]
        gap = max(0.0, GAP_TARGET - rate)
        status = "OK" if rate >= min_rate else "FAIL"
        print(f"  {name:18} rate={rate:.4f} min={min_rate:.4f} gap_a_70%={gap:.4f} [{status}]")
        if status == "FAIL":
            failed = True
    print("Umbrales: Core >= 0.70 (politica); Sales.Module >= 0.80 e Inventory.Module >= 0.72 "
          "(baselines 8.26-E4, deuda saldada). Detalle en docs/reporte.txt Rev 8.26.")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())