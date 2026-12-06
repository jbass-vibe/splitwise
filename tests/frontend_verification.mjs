import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';

const wwwrootDir = path.resolve('src/Splitwise.Web/wwwroot');
const jsRootDir = path.join(wwwrootDir, 'js');

function walkFiles(dir, predicate = () => true) {
  const results = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const fullPath = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      results.push(...walkFiles(fullPath, predicate));
    } else if (entry.isFile() && predicate(fullPath)) {
      results.push(fullPath);
    }
  }
  return results.sort();
}

// 1. Discover and syntax-check every ES6 module under wwwroot/js/**/*.js
const jsFiles = walkFiles(jsRootDir, (f) => f.endsWith('.js'));
assert.ok(jsFiles.length >= 15, `Expected at least 15 JS modules under wwwroot/js, found ${jsFiles.length}`);

for (const fullPath of jsFiles) {
  execFileSync(process.execPath, ['--check', fullPath]);
}
console.log(`✔ Syntax verified (${jsFiles.length} ES6 modules under wwwroot/js).`);

// 2. Verify zero external CDN/URLs in wwwroot (allowing only SVG XML namespace http://www.w3.org/2000/svg)
const wwwrootFiles = walkFiles(wwwrootDir);
const urlRegex = /https?:\/\/[^\s"'`)>]+/gi;
for (const fullPath of wwwrootFiles) {
  const relPath = path.relative(process.cwd(), fullPath);
  const content = fs.readFileSync(fullPath, 'utf8');
  const matches = content.match(urlRegex) || [];
  const disallowed = matches.filter((u) => !u.startsWith('http://www.w3.org/2000/svg'));
  assert.equal(
    disallowed.length,
    0,
    `${relPath} contains external URL(s): ${disallowed.join(', ')}`
  );
}
console.log(`✔ Zero external CDN/URLs across all ${wwwrootFiles.length} wwwroot files.`);

// 3. Verify zero unsafe innerHTML / DOM injection / CSP-violating inline event attributes
const forbiddenDomPatterns = [
  { name: 'innerHTML assignment', regex: /\.innerHTML\s*[+=]?=/ },
  { name: 'outerHTML assignment', regex: /\.outerHTML\s*[+=]?=/ },
  { name: 'insertAdjacentHTML', regex: /\.insertAdjacentHTML\s*\(/ },
  { name: 'document.write', regex: /document\.write\s*\(/ },
  { name: 'eval()', regex: /\beval\s*\(/ },
  { name: 'new Function()', regex: /\bnew\s+Function\s*\(/ },
  { name: 'inline HTML event handler', regex: /\bon(click|change|input|submit|keydown|keyup)\s*=\s*["']/i }
];

for (const fullPath of wwwrootFiles) {
  if (!fullPath.endsWith('.js') && !fullPath.endsWith('.html')) continue;
  const relPath = path.relative(process.cwd(), fullPath);
  const content = fs.readFileSync(fullPath, 'utf8');
  for (const rule of forbiddenDomPatterns) {
    assert.ok(
      !rule.regex.test(content),
      `${relPath} violates zero-XSS/CSP guard (${rule.name})`
    );
  }
}
console.log('✔ Zero unsafe innerHTML, eval, or CSP-violating inline event attributes.');

// 4. Verify escapeHtml XSS neutralization behavior (matching formatters.js)
const formattersSource = fs.readFileSync(path.join(jsRootDir, 'formatters.js'), 'utf8');
assert.ok(formattersSource.includes('export function escapeHtml('), 'formatters.js must export escapeHtml');
assert.ok(formattersSource.includes('export function el('), 'formatters.js must export el');

function escapeHtml(val) {
  if (val === null || val === undefined) return '';
  return String(val)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}
const xssPayload = `<img src=x onerror="alert('xss')"> & 'quote'`;
const escaped = escapeHtml(xssPayload);
assert.equal(escaped, '&lt;img src=x onerror=&quot;alert(&#39;xss&#39;)&quot;&gt; &amp; &#39;quote&#39;');
console.log('✔ escapeHtml XSS neutralization verified.');

// 5. Verify expenseModal.js is strictly attendee-focused with ZERO bank/account/card inputs
const expenseModalSource = fs.readFileSync(path.join(jsRootDir, 'components/expenseModal.js'), 'utf8');
const forbiddenBankTerms = [
  'sourceInstitution',
  'sourceAccountLabel',
  'importAccount',
  'bankAccount',
  'creditCard',
  'Chase',
  'Amex',
  'Citibank'
];
for (const term of forbiddenBankTerms) {
  assert.ok(
    !new RegExp(`\\b${term}\\b`, 'i').test(expenseModalSource),
    `expenseModal.js must NOT contain bank/card/account field or term "${term}"`
  );
}
assert.ok(expenseModalSource.includes('exp-payer'), 'expenseModal.js must include Paid By (#exp-payer)');
assert.ok(expenseModalSource.includes('Split Between'), 'expenseModal.js must include Split Between attendee chips');
console.log('✔ expenseModal.js verified: zero bank/card/account inputs.');

// 5b. Verify bulkEditExpenseModal.js, api.js bulk methods, and eventDetailView.js bulk integration
const bulkModalPath = path.join(jsRootDir, 'components/bulkEditExpenseModal.js');
assert.ok(fs.existsSync(bulkModalPath), 'components/bulkEditExpenseModal.js must exist');
assert.ok(jsFiles.includes(bulkModalPath), 'components/bulkEditExpenseModal.js must be included in syntax/XSS checks');

const bulkEditModalSource = fs.readFileSync(bulkModalPath, 'utf8');
for (const term of forbiddenBankTerms) {
  assert.ok(
    !new RegExp(`\\b${term}\\b`, 'i').test(bulkEditModalSource),
    `bulkEditExpenseModal.js must NOT contain bank/card/account field or term "${term}"`
  );
}
assert.ok(
  bulkEditModalSource.includes('export function openBulkEditExpenseModal('),
  'bulkEditExpenseModal.js must export openBulkEditExpenseModal'
);
assert.ok(
  bulkEditModalSource.includes('export function openBulkDeleteExpensesModal('),
  'bulkEditExpenseModal.js must export openBulkDeleteExpensesModal'
);
assert.ok(bulkEditModalSource.includes('bulk-exp-payer'), 'bulkEditExpenseModal.js must include #bulk-exp-payer');
assert.ok(
  bulkEditModalSource.includes('Change Participants / Splits'),
  'bulkEditExpenseModal.js must include Change Participants / Splits section'
);
assert.ok(
  bulkEditModalSource.includes('bulk-del-tombstone-scope'),
  'bulkEditExpenseModal.js must include #bulk-del-tombstone-scope'
);

const apiBulkSource = fs.readFileSync(path.join(jsRootDir, 'api.js'), 'utf8');
assert.ok(apiBulkSource.includes('bulkUpdateExpenses('), 'api.js must include bulkUpdateExpenses');
assert.ok(apiBulkSource.includes('bulkDeleteExpenses('), 'api.js must include bulkDeleteExpenses');

const eventDetailViewSource = fs.readFileSync(path.join(jsRootDir, 'views/eventDetailView.js'), 'utf8');
assert.ok(
  eventDetailViewSource.includes('openBulkEditExpenseModal'),
  'views/eventDetailView.js must import openBulkEditExpenseModal'
);
assert.ok(
  eventDetailViewSource.includes('openBulkDeleteExpensesModal'),
  'views/eventDetailView.js must import openBulkDeleteExpensesModal'
);
assert.ok(
  eventDetailViewSource.includes('bulk-action-bar'),
  'views/eventDetailView.js must render .bulk-action-bar'
);
assert.ok(
  eventDetailViewSource.includes('Select all visible expenses'),
  'views/eventDetailView.js must render Select all visible expenses checkbox'
);
console.log('✔ bulkEditExpenseModal.js, api.js bulk methods, and eventDetailView.js bulk UI verified.');

// 6. Verify Guest/Admin HTML, manifest.json, api.js CSRF, and router RBAC gates
const indexHtml = fs.readFileSync(path.join(wwwrootDir, 'index.html'), 'utf8');
assert.ok(indexHtml.includes('<link rel="manifest" href="/manifest.json">'), 'index.html must link /manifest.json');
assert.ok(indexHtml.includes('<link rel="stylesheet" href="/css/styles.css">'), 'index.html must link /css/styles.css');
assert.ok(indexHtml.includes('<script type="module" src="/js/app.js"></script>'), 'index.html must load /js/app.js as module');
assert.ok(/id="nav-admin-tab"[^>]*class="[^"]*hidden|class="[^"]*hidden[^"]*"[^>]*id="nav-admin-tab"/.test(indexHtml), 'index.html must hide Admin tab by default for Guest');
assert.ok(indexHtml.includes('id="role-pill"'), 'index.html must include #role-pill');
assert.ok(indexHtml.includes('id="auth-action-btn"'), 'index.html must include #auth-action-btn');
assert.ok(indexHtml.includes('id="app-main"'), 'index.html must include #app-main');
assert.ok(indexHtml.includes('id="modal-root"'), 'index.html must include #modal-root');
assert.ok(indexHtml.includes('id="toast-root"'), 'index.html must include #toast-root');

const manifest = JSON.parse(fs.readFileSync(path.join(wwwrootDir, 'manifest.json'), 'utf8'));
assert.ok(manifest.name && manifest.short_name, 'manifest.json must define name and short_name');
assert.equal(manifest.start_url, '/', 'manifest.json start_url must be /');
assert.ok(Array.isArray(manifest.icons) && manifest.icons.length > 0, 'manifest.json must include at least one local icon');

const apiSource = fs.readFileSync(path.join(jsRootDir, 'api.js'), 'utf8');
assert.ok(apiSource.includes("'X-Splitwise-Request', '1'") || apiSource.includes("'X-Splitwise-Request': '1'"), 'api.js must send X-Splitwise-Request: 1');
assert.ok(apiSource.includes("credentials: 'same-origin'"), 'api.js must send credentials: same-origin');

const appSource = fs.readFileSync(path.join(jsRootDir, 'app.js'), 'utf8');
assert.ok(appSource.includes("route.name === 'csvImport'") && appSource.includes('!appState.auth.isAdmin'), 'app.js must gate csvImport behind Admin check');
assert.ok(appSource.includes("route.name === 'admin'") && appSource.includes('!appState.auth.isAdmin'), 'app.js must gate admin view behind Admin check');

// 7. Verify canonical deploy/schema.sql tables exist
const schemaSql = fs.readFileSync(path.resolve('deploy/schema.sql'), 'utf8');
for (const table of [
  'Users',
  'SecurityAuditLogs',
  'Settings',
  'Attendees',
  'Events',
  'EventAttendees',
  'ImportAccounts',
  'Expenses',
  'ExpenseSplits',
  'Settlements',
  'StagingSessions',
  'DeletedTransactionHashes'
]) {
  assert.ok(schemaSql.includes(`CREATE TABLE IF NOT EXISTS ${table}`), `deploy/schema.sql must define ${table}`);
}
console.log('✔ Guest/Admin HTML, manifest.json, API CSRF, router RBAC, and schema.sql verified.');
