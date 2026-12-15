import { useEffect, useState } from 'react';
import { ChevronLeft, ChevronRight, ChevronsLeft, ChevronsRight, ArrowRight } from 'lucide-react';
import { sanitizeIntegerInput } from '../../../utils/inputSanitizers';

/**
 * Integrated pagination footer equivalent to the enterprise WPF footer:
 * count/range summary on the left, pager and "go to" on the right.
 *
 * It is intentionally separate from `components/ui/Pagination` so the views
 * outside the parity scope keep their current pagination card unchanged.
 */
export default function EnterprisePagination({
  currentPage = 1,
  totalPages = 1,
  totalCount = 0,
  onPageChange,
  loading = false,
  itemLabel = 'registros',
  itemLabelSingular = null,
  pageSize = 0,
  leading = null,
}) {
  const [goToPage, setGoToPage] = useState(String(currentPage));

  useEffect(() => {
    setGoToPage(currentPage > 0 ? String(currentPage) : '1');
  }, [currentPage]);

  const safeTotalPages = Number.isFinite(totalPages) && totalPages > 0 ? totalPages : 0;
  const canGoFirst = currentPage > 1 && safeTotalPages > 1;
  const canGoPrevious = currentPage > 1 && safeTotalPages > 1;
  const canGoNext = currentPage < safeTotalPages && safeTotalPages > 1;
  const canGoLast = currentPage < safeTotalPages && safeTotalPages > 1;

  const startPage = Math.max(1, currentPage - 2);
  const endPage = Math.min(safeTotalPages, currentPage + 2);
  const pageNumbers = safeTotalPages > 0 && endPage >= startPage
    ? Array.from({ length: endPage - startPage + 1 }, (_, index) => startPage + index)
    : [];

  const handlePageClick = (page) => {
    if (page >= 1 && page <= safeTotalPages && page !== currentPage && !loading) {
      onPageChange?.(page);
    }
  };

  const handleGoSubmit = (event) => {
    event.preventDefault();
    const parsed = Number.parseInt(goToPage, 10);
    if (!Number.isNaN(parsed) && safeTotalPages > 0) {
      const clamped = Math.min(safeTotalPages, Math.max(1, parsed));
      if (clamped !== currentPage) {
        onPageChange?.(clamped);
      } else {
        setGoToPage(String(clamped));
      }
      return;
    }
    setGoToPage(currentPage > 0 ? String(currentPage) : '1');
  };

  const resolvedPageSize = pageSize > 0
    ? pageSize
    : (safeTotalPages > 0 ? Math.ceil(totalCount / safeTotalPages) : 0);
  const rangeStart = totalCount > 0 ? (currentPage - 1) * resolvedPageSize + 1 : 0;
  const rangeEnd = totalCount > 0 ? Math.min(totalCount, currentPage * resolvedPageSize) : 0;

  const resolvedItemLabel = totalCount === 1 && itemLabelSingular
    ? itemLabelSingular
    : itemLabel;
  const countText = totalCount > 0
    ? `Mostrando ${rangeStart}-${rangeEnd} de ${totalCount} ${resolvedItemLabel}`
    : `0 ${itemLabel}`;

  return (
    <div className="ent-pagination">
      <div className="ent-pagination-info">
        {leading}
        <span className="ent-pagination-count">{countText}</span>
        <span className="ent-pagination-sep" aria-hidden="true">·</span>
        <span className="ent-pagination-page">
          Página {currentPage} de {Math.max(safeTotalPages, 0)}
        </span>
      </div>

      <nav className="ent-pager" aria-label="Paginación">
        <button
          type="button"
          className="ent-pager-btn"
          onClick={() => handlePageClick(1)}
          disabled={!canGoFirst || loading}
          title="Primera página"
          aria-label="Primera página"
        >
          <ChevronsLeft size={15} />
        </button>
        <button
          type="button"
          className="ent-pager-btn"
          onClick={() => handlePageClick(currentPage - 1)}
          disabled={!canGoPrevious || loading}
          title="Página anterior"
          aria-label="Página anterior"
        >
          <ChevronLeft size={15} />
        </button>

        {pageNumbers.map((page) => (
          <button
            key={page}
            type="button"
            className={`ent-pager-btn${page === currentPage ? ' is-active' : ''}`}
            onClick={() => handlePageClick(page)}
            disabled={loading}
            aria-current={page === currentPage ? 'page' : undefined}
          >
            {page}
          </button>
        ))}

        <button
          type="button"
          className="ent-pager-btn"
          onClick={() => handlePageClick(currentPage + 1)}
          disabled={!canGoNext || loading}
          title="Página siguiente"
          aria-label="Página siguiente"
        >
          <ChevronRight size={15} />
        </button>
        <button
          type="button"
          className="ent-pager-btn"
          onClick={() => handlePageClick(safeTotalPages)}
          disabled={!canGoLast || loading}
          title="Última página"
          aria-label="Última página"
        >
          <ChevronsRight size={15} />
        </button>
      </nav>

      <form className="ent-pager-goto" onSubmit={handleGoSubmit}>
        <label htmlFor="ent-goto-page">Ir a:</label>
        <input
          id="ent-goto-page"
          type="text"
          inputMode="numeric"
          maxLength={6}
          value={goToPage}
          onFocus={(event) => event.target.select()}
          onClick={(event) => event.target.select()}
          onChange={(event) => setGoToPage(sanitizeIntegerInput(event.target.value, { maxLength: 6 }))}
          onPaste={(event) => {
            event.preventDefault();
            setGoToPage(sanitizeIntegerInput(event.clipboardData?.getData('text') ?? '', { maxLength: 6 }));
          }}
          disabled={safeTotalPages <= 0 || loading}
          className="ent-pager-goto-input"
          aria-label="Número de página"
        />
        <button
          type="submit"
          className="ent-pager-btn ent-pager-goto-btn"
          disabled={safeTotalPages <= 0 || loading}
          title="Ir a la página"
          aria-label="Ir a la página"
        >
          <ArrowRight size={14} />
        </button>
      </form>
    </div>
  );
}
