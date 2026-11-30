let openModalCount = 0;
const openModalStack = [];
let nextModalToken = 1;

/**
 * Registra un modal abierto y devuelve su release. El release expone `isTopmost()` para que
 * los listeners de Escape solo cierren el modal que está realmente encima.
 */
export function registerOpenModal() {
  const token = nextModalToken++;
  openModalCount += 1;
  openModalStack.push(token);

  let released = false;
  const release = () => {
    if (released) return;
    released = true;
    openModalCount = Math.max(0, openModalCount - 1);
    const index = openModalStack.lastIndexOf(token);
    if (index >= 0) {
      openModalStack.splice(index, 1);
    }
  };

  release.isTopmost = () => openModalStack.length > 0
    && openModalStack[openModalStack.length - 1] === token;

  return release;
}

export function hasOpenModals() {
  return openModalCount > 0;
}

export function resetOpenModals() {
  openModalCount = 0;
  openModalStack.length = 0;
}
