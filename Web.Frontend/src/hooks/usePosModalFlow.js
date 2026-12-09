import { useState, useCallback } from 'react';

/**
 * LOTE 22C (S6): compuerta única para atajos y pistola. Incluye el modal externo (checkout,
 * espera, éxito…) y las confirmaciones locales que no viven en `activeModal`.
 * @param {{ activeModal?: string|null, isConfirmClearOpen?: boolean, isConfirmExitOpen?: boolean }} state
 * @returns {boolean}
 */
export function resolveIsAnyModalOpen({
  activeModal = null,
  isConfirmClearOpen = false,
  isConfirmExitOpen = false,
} = {}) {
  return Boolean(activeModal) || Boolean(isConfirmClearOpen) || Boolean(isConfirmExitOpen);
}

export function usePosModalFlow(isExternalModalOpen = false, onCloseExternalModal = null) {
  const [isCustomerModalOpen, setIsCustomerModalOpen] = useState(false);
  const [isScannerOpen, setIsScannerOpen] = useState(false);
  const [variantParentProduct, setVariantParentProduct] = useState(null);
  const [isManualPriceOpen, setIsManualPriceOpen] = useState(false);

  const activeModal = isExternalModalOpen
    ? 'external'
    : isManualPriceOpen
    ? 'manualPrice'
    : isCustomerModalOpen
    ? 'customer'
    : isScannerOpen
    ? 'scanner'
    : variantParentProduct
    ? 'variant'
    : null;

  const handleCloseActiveModal = useCallback(() => {
    if (isManualPriceOpen) {
      setIsManualPriceOpen(false);
      return true;
    }
    if (variantParentProduct) {
      setVariantParentProduct(null);
      return true;
    }
    if (isCustomerModalOpen) {
      setIsCustomerModalOpen(false);
      return true;
    }
    if (isScannerOpen) {
      setIsScannerOpen(false);
      return true;
    }
    if (onCloseExternalModal) {
      const res = onCloseExternalModal();
      return res !== undefined ? res : true;
    }
    return false;
  }, [isManualPriceOpen, variantParentProduct, isCustomerModalOpen, isScannerOpen, onCloseExternalModal]);

  return {
    activeModal,
    isCustomerModalOpen,
    setIsCustomerModalOpen,
    isScannerOpen,
    setIsScannerOpen,
    variantParentProduct,
    setVariantParentProduct,
    isManualPriceOpen,
    setIsManualPriceOpen,
    handleCloseActiveModal,
  };
}
