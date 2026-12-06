// El backend serializa UnitOfMeasureType como enum numérico; algunas respuestas legacy lo
// envían como texto. El detalle debe mostrar la etiqueta legible (Kg, Grs, Lb...), nunca el
// ordinal (1, 2, 3...).
const UNIT_LABELS = Object.freeze(['Und', 'Kg', 'Grs', 'Lb', 'Oz', 'Lt', 'Ml']);

const UNIT_BY_NAME = Object.freeze(
  Object.fromEntries(UNIT_LABELS.map((label) => [label.toLowerCase(), label]))
);

export function resolveUnitOfMeasureLabel(value) {
  if (value === null || value === undefined || value === '') {
    return 'Und';
  }

  if (typeof value === 'number' && Number.isInteger(value)) {
    return UNIT_LABELS[value] ?? 'Und';
  }

  const text = String(value).trim();
  if (/^\d+$/.test(text)) {
    return UNIT_LABELS[Number(text)] ?? 'Und';
  }

  return UNIT_BY_NAME[text.toLowerCase()] ?? text;
}
