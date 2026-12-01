import { chromium } from '@playwright/test';

const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1366, height: 768 } });
await page.goto('http://127.0.0.1:5174/modal-preview.html?theme=light');
await page.waitForTimeout(1000);

const data = await page.evaluate(() => {
  const tableBody = document.querySelector('.ppd-table-body');
  const rows = [...document.querySelectorAll('.ppd-row')];
  const lastRow = rows[rows.length - 1];
  const lastInput = lastRow?.querySelector('input');
  const rect = (element) => element ? element.getBoundingClientRect().toJSON() : null;
  return {
    viewport: { width: innerWidth, height: innerHeight },
    tableBody: {
      rect: rect(tableBody),
      clientHeight: tableBody?.clientHeight,
      scrollHeight: tableBody?.scrollHeight,
      scrollTop: tableBody?.scrollTop,
    },
    lastRow: rect(lastRow),
    lastInput: rect(lastInput),
    modal: rect(document.querySelector('.ppd-modal')),
    form: rect(document.querySelector('.ppd-form')),
  };
});

console.log(JSON.stringify(data, null, 2));
await browser.close();
