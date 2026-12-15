import { useState, useEffect, useRef } from 'react';
import { roundQty } from '../../utils/money';
import { sanitizeQuantityInput, QUANTITY_FRACTIONAL_MAX_LENGTH, QUANTITY_INTEGER_MAX_LENGTH } from '../../utils/inputSanitizers';

export function shouldSyncQuantityFromProps(isFocused, currentQty) {
  return !isFocused
    && currentQty !== undefined
    && currentQty !== null
    && currentQty !== '';
}

/**
 * 14B/S4: borrador local de una pulsación. No emite `onUpdateQty`: teclear solo actualiza el
 * texto/borrador y el compromiso ocurre en blur/Enter. Devuelve null si la tecla no es válida.
 * @param {string} inputStr
 * @param {boolean} isFractional
 * @returns {{ localVal: string, draftQty: number|string|undefined, notifyDraft: boolean } | null}
 */
export function applyQuantityDraft(inputStr, isFractional) {
  if (inputStr === '') {
    return { localVal: '', draftQty: '', notifyDraft: true };
  }

  if (!isFractional) {
    if (!/^\d+$/.test(inputStr)) return null;
    const parsedInt = parseInt(inputStr, 10);
    const numeric = !isNaN(parsedInt) && parsedInt > 0;
    return { localVal: inputStr, draftQty: numeric ? parsedInt : undefined, notifyDraft: numeric };
  }

  if (!/^\d*[,.]?\d{0,3}$/.test(inputStr)) return null;
  if (inputStr === '.' || inputStr === ',' || inputStr.endsWith('.') || inputStr.endsWith(',')) {
    return { localVal: inputStr, draftQty: undefined, notifyDraft: false };
  }

  const parsedFloat = parseFloat(inputStr.replace(',', '.'));
  const rounded = roundQty(parsedFloat);
  const numeric = !isNaN(parsedFloat) && parsedFloat > 0;
  return { localVal: inputStr, draftQty: numeric ? rounded : undefined, notifyDraft: numeric };
}

/**
 * 14B/S4: valor final a comprometer al perder foco/Enter, normalizado según la fraccionalidad.
 * @param {string} localVal
 * @param {{ isFractional: boolean, currentQty?: number|string, defaultQty?: number }} options
 * @returns {number}
 */
export function resolveQuantityCommit(localVal, { isFractional, currentQty, defaultQty = 1 }) {
  if (!localVal || localVal === '.' || localVal === ',') {
    return (typeof currentQty === 'number' && currentQty > 0)
      ? (!isFractional ? Math.max(1, Math.trunc(currentQty)) : currentQty)
      : defaultQty;
  }

  const parsed = parseFloat(localVal.replace(',', '.'));
  if (isNaN(parsed) || parsed <= 0) return defaultQty;
  if (!isFractional) return Math.max(1, Math.trunc(parsed));
  return roundQty(parsed);
}

/** 14B/S4: solo se emite onUpdateQty cuando el valor difiere del prop y del último commit. */
export function shouldCommitQuantity(newQty, propQty, lastCommitted) {
  return newQty !== propQty && lastCommitted !== newQty;
}

export default function QuantityInput({ item, value, isFractional: isFractionalProp, onUpdateQty, onChange, className, style }) {
  const isFractional = Boolean(
    isFractionalProp ?? (
      item?.isFractional ||
      item?.isFractionable ||
      (item?.unitOfMeasure && item.unitOfMeasure !== 'Und' && item.unitOfMeasure !== 0)
    )
  );
  const currentQty = item?.quantity !== undefined && item?.quantity !== null ? item.quantity : (value !== undefined && value !== null ? value : '');
  const itemId = item?.id ?? item?.productId ?? 0;
  const [localVal, setLocalVal] = useState(String(currentQty ?? ''));
  const isFocusedRef = useRef(false);
  const lastCommittedRef = useRef(null);

  useEffect(() => {
    // Mientras el usuario escribe, el valor local es la fuente de verdad. Si el padre
    // re-renderiza con la cantidad normalizada (p. ej. "1." -> 1), reescribir el input
    // borra el punto decimal o mueve la selección y no deja continuar tecleando.
    if (shouldSyncQuantityFromProps(isFocusedRef.current, currentQty)) {
      setLocalVal(String(currentQty));
      lastCommittedRef.current = Number(currentQty);
    }
  }, [currentQty]);

  // onUpdateQty sólo se dispara al confirmar (blur/Enter): teclear no debe generar una
  // petición por pulsación ni competir por xmin. onChange sigue notificando el borrador a
  // los padres que mantienen estado local (EditSaleModal). 14B/S4: el borrador vive en
  // applyQuantityDraft y el compromiso en resolveQuantityCommit/shouldCommitQuantity.
  const commitQuantity = (newQty) => {
    if (!shouldCommitQuantity(newQty, Number(currentQty), lastCommittedRef.current)) return;
    lastCommittedRef.current = newQty;
    if (onUpdateQty) onUpdateQty(itemId, newQty);
  };

  const applyDraftText = (text) => {
    const draft = applyQuantityDraft(text, isFractional);
    if (!draft) return;

    setLocalVal(draft.localVal);
    if (draft.notifyDraft && onChange) onChange(draft.draftQty);
  };

  const handleChange = (e) => {
    applyDraftText(e.target.value);
  };

  // Paste is sanitized through the same pure rules as typing: letters/e/+/- and malformed
  // decimals never reach the draft; oversized pastes are capped after stripping.
  const handlePaste = (e) => {
    e.preventDefault();
    const pasted = e.clipboardData?.getData('text') ?? '';
    applyDraftText(sanitizeQuantityInput(pasted, { allowDecimal: isFractional }));
  };

  const handleBlur = () => {
    const committedQty = resolveQuantityCommit(localVal, { isFractional, currentQty });
    setLocalVal(String(committedQty));
    commitQuantity(committedQty);
  };

  const handleKeyDown = (e) => {
    // Si el producto no es fraccionable, bloquear activamente las teclas de punto y coma
    if (!isFractional && (e.key === '.' || e.key === ',' || e.key === 'Decimal')) {
      e.preventDefault();
      return;
    }
    if (e.key === 'Enter') {
      e.target.blur();
    }
  };

  return (
    <input
      type="text"
      inputMode={isFractional ? "decimal" : "numeric"}
      maxLength={isFractional ? QUANTITY_FRACTIONAL_MAX_LENGTH : QUANTITY_INTEGER_MAX_LENGTH}
      className={className || "qty-val-input"}
      value={localVal}
      onChange={handleChange}
      onPaste={handlePaste}
      onFocus={() => { isFocusedRef.current = true; }}
      onBlur={() => {
        isFocusedRef.current = false;
        handleBlur();
      }}
      onKeyDown={handleKeyDown}
      onClick={(e) => {
        e.stopPropagation();
        e.target.select();
      }}
      style={style}
    />
  );
}
