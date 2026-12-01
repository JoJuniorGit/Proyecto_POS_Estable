import React from 'react';
import { createRoot } from 'react-dom/client';
import PartialDeliveryModal from './src/components/pending/PartialDeliveryModal';
import './src/index.css';
import './src/utilities.css';

const params = new URLSearchParams(window.location.search);
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';

document.documentElement.setAttribute('data-theme', theme);
document.body.style.background = theme === 'dark' ? '#0F172A' : '#F8FAFC';

const pickup = {
  saleId: 301,
  invoiceNumber: 290,
  customerName: 'Maria Rodriguez',
  items: [
    { saleItemId: 701, productName: 'Harina PAN 1Kg', totalQuantity: 5.5, deliveredQuantity: 2.5, pendingQuantity: 3 },
    { saleItemId: 702, productName: 'Arroz 1Kg', totalQuantity: 2.5, deliveredQuantity: 0.5, pendingQuantity: 2 },
    { saleItemId: 703, productName: 'Café Molido 500g', totalQuantity: 12, deliveredQuantity: 0, pendingQuantity: 12 },
    { saleItemId: 704, productName: 'Aceite Vegetal 1L', totalQuantity: 4, deliveredQuantity: 0, pendingQuantity: 4 },
    { saleItemId: 705, productName: 'Azúcar Refinada 1Kg', totalQuantity: 6, deliveredQuantity: 1, pendingQuantity: 5 },
  ],
};

createRoot(document.getElementById('root')).render(
  <PartialDeliveryModal pickup={pickup} onClose={() => {}} onConfirm={async () => {}} />
);
