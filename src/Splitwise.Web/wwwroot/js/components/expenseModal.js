import { api } from '../api.js';
import {
    el,
    clearEl,
    getDecimalPlaces,
    toMinorUnits,
    fromMinorUnits,
    formatMinor,
    formatUsdCents
} from '../formatters.js';
import { openModal, closeModal } from './modal.js';
import { showToast } from './toast.js';

const COMMON_CATEGORIES = [
    'General',
    'Dining',
    'Lodging',
    'Transport',
    'Groceries',
    'Activities',
    'Shopping',
    'Utilities',
    'Flights',
    'Entertainment'
];

const SPLIT_MODES = [
    { id: 'Equal', label: 'Equal (Default)' },
    { id: 'Exact', label: 'Exact' },
    { id: 'Percent', label: 'Percent' },
    { id: 'Shares', label: 'Shares' }
];

function todayIsoDate() {
    return new Date().toISOString().slice(0, 10);
}

function computeLocalSplitPreview({
    splitMode,
    signedOriginalMinor,
    signedBaseUsdCents,
    selectedAttendees,
    inputMap,
    currencyCode,
    currencies
}) {
    if (!selectedAttendees.length) {
        return { valid: false, error: 'Select at least one participant.', rows: [] };
    }

    const ordered = [...selectedAttendees].sort((a, b) => a.attendeeId - b.attendeeId);
    const absOriginal = Math.abs(signedOriginalMinor);
    const sign = signedOriginalMinor < 0 ? -1 : 1;

    const allocate = (absTotal, mode, weightsOrUnits) => {
        const n = ordered.length;
        if (mode === 'Equal') {
            const base = Math.floor(absTotal / n);
            const rem = absTotal % n;
            return ordered.map((_, idx) => (idx < rem ? base + 1 : base));
        }
        if (mode === 'Exact') {
            return weightsOrUnits.map((v) => Math.round(v));
        }
        // Percent or Shares: largest-remainder method
        const totalWeight = weightsOrUnits.reduce((acc, v) => acc + v, 0);
        if (totalWeight <= 0) {
            return ordered.map(() => 0);
        }
        const raw = weightsOrUnits.map((w, idx) => {
            const exact = absTotal * (w / totalWeight);
            const floored = Math.floor(exact);
            return { idx, floored, frac: exact - floored };
        });
        let remaining = absTotal - raw.reduce((acc, r) => acc + r.floored, 0);
        const byFrac = [...raw].sort((a, b) => {
            if (Math.abs(b.frac - a.frac) > 1e-12) {
                return b.frac - a.frac;
            }
            return ordered[a.idx].attendeeId - ordered[b.idx].attendeeId;
        });
        const result = raw.map((r) => r.floored);
        for (let i = 0; i < remaining && i < byFrac.length; i++) {
            result[byFrac[i].idx] += 1;
        }
        return result;
    };

    let values = [];
    if (splitMode === 'Exact') {
        values = ordered.map((a) => {
            const raw = Number(inputMap.get(a.attendeeId) ?? 0);
            if (!Number.isFinite(raw) || raw < 0) {
                return NaN;
            }
            return toMinorUnits(raw, currencyCode, currencies);
        });
        if (values.some((v) => Number.isNaN(v))) {
            return { valid: false, error: 'Exact amounts must be non-negative numbers.', rows: [] };
        }
        const sumMinor = values.reduce((acc, v) => acc + v, 0);
        if (absOriginal > 0 && sumMinor !== absOriginal) {
            const diff = absOriginal - sumMinor;
            const diffLabel = formatMinor(Math.abs(diff), currencyCode, currencies);
            return {
                valid: false,
                error: diff > 0
                    ? `Exact splits are short by ${diffLabel}.`
                    : `Exact splits exceed total by ${diffLabel}.`,
                rows: []
            };
        }
    } else if (splitMode === 'Percent') {
        values = ordered.map((a) => Number(inputMap.get(a.attendeeId) ?? 0));
        if (values.some((v) => !Number.isFinite(v) || v < 0)) {
            return { valid: false, error: 'Percentages must be non-negative.', rows: [] };
        }
        const sumPct = values.reduce((acc, v) => acc + v, 0);
        if (Math.abs(sumPct - 100) > 0.01) {
            return {
                valid: false,
                error: `Percentages sum to ${sumPct.toFixed(2)}% (must equal 100%).`,
                rows: []
            };
        }
    } else if (splitMode === 'Shares') {
        values = ordered.map((a) => Number(inputMap.get(a.attendeeId) ?? 1));
        if (values.some((v) => !Number.isFinite(v) || v <= 0)) {
            return { valid: false, error: 'All share weights must be greater than 0.', rows: [] };
        }
    }

    const origSharesAbs = allocate(absOriginal, splitMode, values);
    let usdSharesAbs = null;
    if (signedBaseUsdCents !== null && signedBaseUsdCents !== undefined) {
        const absUsd = Math.abs(signedBaseUsdCents);
        usdSharesAbs = splitMode === 'Exact'
            ? allocate(absUsd, 'Shares', origSharesAbs.map((v) => (v > 0 ? v : 0.0001)))
            : allocate(absUsd, splitMode, values);
    }

    const rows = ordered.map((att, idx) => ({
        attendeeId: att.attendeeId,
        fullName: att.fullName,
        shareOriginalMinor: origSharesAbs[idx] * sign,
        shareBaseUsdCents: usdSharesAbs ? usdSharesAbs[idx] * sign : null,
        inputValue: splitMode === 'Equal' ? null : values[idx]
    }));

    return { valid: true, error: null, rows };
}

export function openExpenseModal({
    event,
    expense = null,
    exchangeRates = null,
    appState,
    onSaved
}) {
    const isEdit = Boolean(expense);
    const attendees = Array.isArray(event?.attendees) ? event.attendees : [];
    const currencies = appState?.currencies || [];

    if (attendees.length === 0) {
        showToast('Add at least one attendee to this event before adding an expense.', 'warning');
        return;
    }

    const initialCurrency = expense?.originalCurrencyCode || event.defaultCurrencyCode || 'USD';
    const initialDecimals = getDecimalPlaces(initialCurrency, currencies);
    const initialAmountMajor = expense
        ? fromMinorUnits(Math.abs(expense.signedOriginalAmountMinor), initialCurrency, currencies)
        : '';

    const defaultParticipantIds = () => {
        const defs = attendees.filter((a) => a.isDefaultParticipant).map((a) => a.attendeeId);
        return defs.length > 0 ? defs : attendees.map((a) => a.attendeeId);
    };

    const selectedIds = new Set(
        isEdit && Array.isArray(expense.splits) && expense.splits.length > 0
            ? expense.splits.map((s) => s.attendeeId)
            : defaultParticipantIds()
    );

    const inputMap = new Map();
    if (isEdit && Array.isArray(expense.splits)) {
        for (const sp of expense.splits) {
            if (expense.splitMode === 'Exact') {
                const minorVal = sp.splitInputValue ?? Math.abs(sp.shareOriginalMinor);
                inputMap.set(sp.attendeeId, fromMinorUnits(minorVal, initialCurrency, currencies));
            } else if (sp.splitInputValue !== null && sp.splitInputValue !== undefined) {
                inputMap.set(sp.attendeeId, Number(sp.splitInputValue));
            }
        }
    }

    let currentSplitMode = expense?.splitMode || 'Equal';
    let currentExpenseType = expense?.expenseType || 'Expense';
    let rateManuallyEdited = isEdit && expense?.exchangeRateToUsd !== null && expense?.exchangeRateToUsd !== undefined;

    function resolveSuggestedRate(currCode) {
        if (currCode === 'USD') {
            return { rate: '1', hint: 'USD base currency (1.0).' };
        }
        const stat = exchangeRates?.currencies?.find((c) => c.currencyCode === currCode);
        if (stat && stat.averageRateToUsd !== null && stat.averageRateToUsd !== undefined) {
            return {
                rate: String(stat.averageRateToUsd),
                hint: `Pre-filled from event CSV average (${stat.averageRateToUsd}).`
            };
        }
        if (currCode === event.defaultCurrencyCode && event.defaultExchangeRateToUsd) {
            return {
                rate: String(event.defaultExchangeRateToUsd),
                hint: `Pre-filled from event default rate (${event.defaultExchangeRateToUsd}).`
            };
        }
        return {
            rate: '',
            hint: 'Optional: leave blank to save as Pending Rate and apply a rate later.'
        };
    }

    const titleInput = el('input', {
        type: 'text',
        className: 'form-control',
        id: 'exp-title',
        required: true,
        maxLength: 200,
        placeholder: 'e.g. Dinner at Bistro',
        value: expense?.title || ''
    });

    const dateInput = el('input', {
        type: 'date',
        className: 'form-control',
        id: 'exp-date',
        required: true,
        value: expense?.expenseDate ? expense.expenseDate.slice(0, 10) : todayIsoDate()
    });

    const amountInput = el('input', {
        type: 'number',
        className: 'form-control',
        id: 'exp-amount',
        required: true,
        min: initialDecimals === 0 ? '1' : '0.01',
        step: initialDecimals === 0 ? '1' : '0.01',
        placeholder: initialDecimals === 0 ? '1000' : '0.00',
        value: initialAmountMajor === '' ? '' : String(initialAmountMajor)
    });

    const currencySelect = el('select', { className: 'form-select', id: 'exp-currency' },
        (currencies.length > 0 ? currencies : [{ code: 'USD', name: 'US Dollar' }]).map((c) =>
            el('option', {
                value: c.code,
                selected: c.code === initialCurrency
            }, `${c.code} — ${c.name || c.code}`)
        )
    );

    const initialRateSuggestion = isEdit
        ? {
            rate: expense.exchangeRateToUsd !== null && expense.exchangeRateToUsd !== undefined
                ? String(expense.exchangeRateToUsd)
                : '',
            hint: expense.rateSource === 'Pending'
                ? 'Currently Pending Rate — enter a rate or leave blank.'
                : `Current rate source: ${expense.rateSource || 'Manual'}.`
        }
        : resolveSuggestedRate(initialCurrency);

    const rateInput = el('input', {
        type: 'number',
        className: 'form-control',
        id: 'exp-rate',
        min: '0.000001',
        step: 'any',
        placeholder: 'e.g. 1.085',
        value: initialRateSuggestion.rate
    });
    const rateHint = el('div', { className: 'form-hint' }, initialRateSuggestion.hint);
    const rateGroup = el('div', { className: 'form-group' }, [
        el('label', { className: 'form-label', for: 'exp-rate' }, 'Exchange Rate to USD (1 Foreign = ? USD)'),
        rateInput,
        rateHint
    ]);

    const categoryDatalist = el('datalist', { id: 'exp-category-list' },
        COMMON_CATEGORIES.map((cat) => el('option', { value: cat }))
    );
    const categoryInput = el('input', {
        type: 'text',
        className: 'form-control',
        id: 'exp-category',
        list: 'exp-category-list',
        value: expense?.category || 'General',
        placeholder: 'General'
    });

    const defaultPayerId = expense?.payerAttendeeId || attendees[0].attendeeId;
    const payerSelect = el('select', { className: 'form-select', id: 'exp-payer' },
        attendees.map((a) =>
            el('option', {
                value: String(a.attendeeId),
                selected: a.attendeeId === defaultPayerId
            }, a.fullName)
        )
    );

    const notesInput = el('textarea', {
        className: 'form-control',
        id: 'exp-notes',
        rows: '2',
        placeholder: 'Optional notes for the group…',
        value: expense?.notes || ''
    });

    // Expense / Refund toggle buttons
    const typeExpenseBtn = el('button', {
        type: 'button',
        className: `btn btn-sm ${currentExpenseType === 'Expense' ? 'btn-primary' : 'btn-secondary'}`
    }, 'Expense');
    const typeRefundBtn = el('button', {
        type: 'button',
        className: `btn btn-sm ${currentExpenseType === 'Refund' ? 'btn-danger' : 'btn-secondary'}`
    }, 'Refund / Credit');

    function updateTypeButtons() {
        typeExpenseBtn.className = `btn btn-sm ${currentExpenseType === 'Expense' ? 'btn-primary' : 'btn-secondary'}`;
        typeRefundBtn.className = `btn btn-sm ${currentExpenseType === 'Refund' ? 'btn-danger' : 'btn-secondary'}`;
    }

    typeExpenseBtn.addEventListener('click', () => {
        currentExpenseType = 'Expense';
        updateTypeButtons();
        renderSplitSection();
    });
    typeRefundBtn.addEventListener('click', () => {
        currentExpenseType = 'Refund';
        updateTypeButtons();
        renderSplitSection();
    });

    const chipsContainer = el('div', { className: 'chip-list' });
    const splitTabsContainer = el('div', { className: 'tabs', style: { marginTop: '0.5rem', marginBottom: '0.75rem' } });
    const splitInputsContainer = el('div', {});
    const splitPreviewContainer = el('div', {});
    const errorBanner = el('div', { className: 'banner banner-danger hidden' });

    function updateRateVisibility() {
        const curr = currencySelect.value;
        const decimals = getDecimalPlaces(curr, currencies);
        amountInput.min = decimals === 0 ? '1' : '0.01';
        amountInput.step = decimals === 0 ? '1' : '0.01';

        if (curr === 'USD') {
            rateGroup.classList.add('hidden');
        } else {
            rateGroup.classList.remove('hidden');
            if (!rateManuallyEdited) {
                const suggestion = resolveSuggestedRate(curr);
                rateInput.value = suggestion.rate;
                rateHint.textContent = suggestion.hint;
            }
        }
    }

    function ensureDefaultValuesForMode(mode) {
        const selected = attendees.filter((a) => selectedIds.has(a.attendeeId));
        if (selected.length === 0) {
            return;
        }
        const curr = currencySelect.value;
        const majorVal = Number(amountInput.value);
        const totalMinor = Number.isFinite(majorVal) && majorVal > 0 ? toMinorUnits(majorVal, curr, currencies) : 0;

        if (mode === 'Percent') {
            const hasAny = selected.some((a) => inputMap.has(a.attendeeId));
            if (!hasAny) {
                const base = Math.floor((10000) / selected.length);
                let rem = 10000 - base * selected.length;
                selected.forEach((a) => {
                    const extra = rem > 0 ? 1 : 0;
                    if (rem > 0) rem--;
                    inputMap.set(a.attendeeId, (base + extra) / 100);
                });
            }
        } else if (mode === 'Shares') {
            selected.forEach((a) => {
                if (!inputMap.has(a.attendeeId) || Number(inputMap.get(a.attendeeId)) <= 0) {
                    inputMap.set(a.attendeeId, 1);
                }
            });
        } else if (mode === 'Exact') {
            const hasAny = selected.some((a) => inputMap.has(a.attendeeId));
            if (!hasAny && totalMinor > 0) {
                const base = Math.floor(totalMinor / selected.length);
                let rem = totalMinor % selected.length;
                selected.forEach((a) => {
                    const minor = base + (rem > 0 ? 1 : 0);
                    if (rem > 0) rem--;
                    inputMap.set(a.attendeeId, fromMinorUnits(minor, curr, currencies));
                });
            }
        }
    }

    function renderChips() {
        clearEl(chipsContainer);
        for (const att of attendees) {
            const isSelected = selectedIds.has(att.attendeeId);
            const chip = el('button', {
                type: 'button',
                className: isSelected ? 'chip chip-active' : 'chip',
                onClick: () => {
                    if (selectedIds.has(att.attendeeId)) {
                        selectedIds.delete(att.attendeeId);
                    } else {
                        selectedIds.add(att.attendeeId);
                    }
                    renderChips();
                    renderSplitSection();
                }
            }, [
                el('span', {
                    className: 'avatar avatar-sm',
                    style: { backgroundColor: att.avatarColor || '#2563EB' }
                }, att.fullName.slice(0, 1).toUpperCase()),
                el('span', {}, att.fullName)
            ]);
            chipsContainer.appendChild(chip);
        }
    }

    function renderSplitTabs() {
        clearEl(splitTabsContainer);
        for (const mode of SPLIT_MODES) {
            const btn = el('button', {
                type: 'button',
                className: currentSplitMode === mode.id ? 'tab-btn active' : 'tab-btn',
                onClick: () => {
                    currentSplitMode = mode.id;
                    inputMap.clear();
                    ensureDefaultValuesForMode(mode.id);
                    renderSplitTabs();
                    renderSplitSection();
                }
            }, mode.label);
            splitTabsContainer.appendChild(btn);
        }
    }

    function renderSplitPreview() {
        clearEl(splitPreviewContainer);
        const curr = currencySelect.value;
        const majorVal = Number(amountInput.value);
        const absMinor = Number.isFinite(majorVal) && majorVal > 0 ? toMinorUnits(majorVal, curr, currencies) : 0;
        const signedMinor = currentExpenseType === 'Refund' ? -absMinor : absMinor;

        let signedUsdCents = null;
        if (curr === 'USD') {
            signedUsdCents = signedMinor;
        } else {
            const rateNum = Number(rateInput.value);
            if (Number.isFinite(rateNum) && rateNum > 0 && absMinor > 0) {
                const absUsd = Math.round(fromMinorUnits(absMinor, curr, currencies) * rateNum * 100);
                signedUsdCents = currentExpenseType === 'Refund' ? -absUsd : absUsd;
            }
        }

        const selected = attendees.filter((a) => selectedIds.has(a.attendeeId));
        const preview = computeLocalSplitPreview({
            splitMode: currentSplitMode,
            signedOriginalMinor: signedMinor,
            signedBaseUsdCents: signedUsdCents,
            selectedAttendees: selected,
            inputMap,
            currencyCode: curr,
            currencies
        });

        if (!preview.valid) {
            splitPreviewContainer.appendChild(
                el('div', { className: 'banner banner-warning', style: { marginBottom: '0' } }, preview.error)
            );
            return preview;
        }

        if (absMinor <= 0) {
            splitPreviewContainer.appendChild(
                el('p', { className: 'form-hint' }, `Splitting among ${selected.length} participant(s). Enter an amount to preview exact shares.`)
            );
            return preview;
        }

        const list = el('div', {
            style: {
                display: 'grid',
                gridTemplateColumns: 'repeat(auto-fit, minmax(180px, 1fr))',
                gap: '0.4rem',
                padding: '0.6rem',
                background: 'var(--bg-subtle)',
                borderRadius: 'var(--radius-sm)',
                fontSize: '0.84rem'
            }
        }, preview.rows.map((r) => {
            const origText = formatMinor(r.shareOriginalMinor, curr, currencies);
            const usdText = curr !== 'USD' && r.shareBaseUsdCents !== null
                ? ` (${formatUsdCents(r.shareBaseUsdCents)})`
                : '';
            return el('div', {
                style: { display: 'flex', justifyContent: 'space-between', gap: '0.4rem' }
            }, [
                el('span', {}, r.fullName),
                el('strong', { className: 'amount-cell' }, `${origText}${usdText}`)
            ]);
        }));

        splitPreviewContainer.appendChild(
            el('div', {}, [
                el('div', { className: 'form-label', style: { marginBottom: '0.35rem' } }, 'Live Penny-Exact Split Preview'),
                list
            ])
        );
        return preview;
    }

    function renderSplitSection() {
        clearEl(splitInputsContainer);
        const selected = attendees.filter((a) => selectedIds.has(a.attendeeId));
        const curr = currencySelect.value;
        const decimals = getDecimalPlaces(curr, currencies);

        if (currentSplitMode !== 'Equal' && selected.length > 0) {
            ensureDefaultValuesForMode(currentSplitMode);
            const rowsEl = el('div', { style: { display: 'flex', flexDirection: 'column', gap: '0.45rem', marginBottom: '0.75rem' } });

            for (const att of selected) {
                const val = inputMap.get(att.attendeeId);
                const inputEl = el('input', {
                    type: 'number',
                    className: 'form-control',
                    style: { width: '130px' },
                    min: currentSplitMode === 'Shares' ? '0.01' : '0',
                    step: currentSplitMode === 'Exact'
                        ? (decimals === 0 ? '1' : '0.01')
                        : (currentSplitMode === 'Percent' ? '0.01' : '0.5'),
                    value: val !== undefined && val !== null ? String(val) : (currentSplitMode === 'Shares' ? '1' : '0'),
                    onInput: (e) => {
                        inputMap.set(att.attendeeId, Number(e.target.value));
                        renderSplitPreview();
                    }
                });

                const suffix = currentSplitMode === 'Percent' ? '%' : (currentSplitMode === 'Shares' ? 'shares' : curr);
                rowsEl.appendChild(
                    el('div', {
                        style: { display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '0.5rem' }
                    }, [
                        el('span', { style: { fontWeight: '500', fontSize: '0.88rem' } }, att.fullName),
                        el('div', { style: { display: 'flex', alignItems: 'center', gap: '0.4rem' } }, [
                            inputEl,
                            el('span', { className: 'form-hint', style: { minWidth: '42px' } }, suffix)
                        ])
                    ])
                );
            }
            splitInputsContainer.appendChild(rowsEl);
        }

        renderSplitPreview();
    }

    currencySelect.addEventListener('change', () => {
        updateRateVisibility();
        renderSplitSection();
    });
    amountInput.addEventListener('input', () => renderSplitPreview());
    rateInput.addEventListener('input', () => {
        rateManuallyEdited = true;
        renderSplitPreview();
    });

    renderChips();
    renderSplitTabs();
    updateRateVisibility();
    renderSplitSection();

    const submitBtn = el('button', { type: 'submit', className: 'btn btn-primary' }, isEdit ? 'Save Changes' : 'Add Expense');
    const cancelBtn = el('button', {
        type: 'button',
        className: 'btn btn-secondary',
        onClick: () => closeModal()
    }, 'Cancel');

    const formEl = el('form', {
        onSubmit: async (e) => {
            e.preventDefault();
            errorBanner.classList.add('hidden');

            const title = titleInput.value.trim();
            const expenseDate = dateInput.value;
            const originalAmountMajor = Number(amountInput.value);
            const curr = currencySelect.value;

            if (!title) {
                errorBanner.textContent = 'Title is required.';
                errorBanner.classList.remove('hidden');
                return;
            }
            if (!expenseDate) {
                errorBanner.textContent = 'Date is required.';
                errorBanner.classList.remove('hidden');
                return;
            }
            if (!Number.isFinite(originalAmountMajor) || originalAmountMajor <= 0) {
                errorBanner.textContent = 'Amount must be greater than zero.';
                errorBanner.classList.remove('hidden');
                return;
            }

            let exchangeRateToUsd = null;
            if (curr === 'USD') {
                exchangeRateToUsd = 1.0;
            } else if (rateInput.value.trim() !== '') {
                const parsedRate = Number(rateInput.value);
                if (!Number.isFinite(parsedRate) || parsedRate <= 0) {
                    errorBanner.textContent = 'Exchange rate must be a positive number.';
                    errorBanner.classList.remove('hidden');
                    return;
                }
                exchangeRateToUsd = parsedRate;
            }

            const preview = renderSplitPreview();
            if (!preview.valid) {
                errorBanner.textContent = preview.error || 'Please check split values.';
                errorBanner.classList.remove('hidden');
                return;
            }

            const payload = {
                payerAttendeeId: Number(payerSelect.value),
                expenseDate,
                title,
                category: categoryInput.value.trim() || 'General',
                expenseType: currentExpenseType,
                splitMode: currentSplitMode,
                originalCurrencyCode: curr,
                originalAmountMajor,
                exchangeRateToUsd,
                notes: notesInput.value.trim() || null,
                splits: preview.rows.map((r) => ({
                    attendeeId: r.attendeeId,
                    value: currentSplitMode === 'Equal' ? null : r.inputValue
                }))
            };

            submitBtn.disabled = true;
            try {
                if (isEdit) {
                    await api.updateExpense(event.eventId, expense.expenseId, payload);
                    showToast('Expense updated.', 'success');
                } else {
                    await api.createExpense(event.eventId, payload);
                    showToast('Expense added.', 'success');
                }
                closeModal();
                if (typeof onSaved === 'function') {
                    await onSaved();
                }
            } catch (err) {
                errorBanner.textContent = err.message || 'Failed to save expense.';
                errorBanner.classList.remove('hidden');
            } finally {
                submitBtn.disabled = false;
            }
        }
    }, [
        errorBanner,
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label' }, 'Type'),
            el('div', { className: 'toolbar-group' }, [typeExpenseBtn, typeRefundBtn])
        ]),
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label', for: 'exp-title' }, 'Title'),
            titleInput
        ]),
        el('div', { className: 'form-row' }, [
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'exp-amount' }, 'Amount'),
                amountInput
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'exp-currency' }, 'Currency'),
                currencySelect
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'exp-date' }, 'Date'),
                dateInput
            ])
        ]),
        rateGroup,
        el('div', { className: 'form-row' }, [
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'exp-payer' }, 'Paid By'),
                payerSelect
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'exp-category' }, 'Category'),
                categoryInput,
                categoryDatalist
            ])
        ]),
        el('div', { className: 'form-group' }, [
            el('div', { className: 'toolbar', style: { marginBottom: '0.4rem' } }, [
                el('label', { className: 'form-label', style: { margin: '0' } }, 'Split Between'),
                el('div', { className: 'toolbar-group' }, [
                    el('button', {
                        type: 'button',
                        className: 'btn btn-xs btn-secondary',
                        onClick: () => {
                            selectedIds.clear();
                            defaultParticipantIds().forEach((id) => selectedIds.add(id));
                            renderChips();
                            renderSplitSection();
                        }
                    }, 'Defaults'),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-xs btn-secondary',
                        onClick: () => {
                            attendees.forEach((a) => selectedIds.add(a.attendeeId));
                            renderChips();
                            renderSplitSection();
                        }
                    }, 'All'),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-xs btn-ghost',
                        onClick: () => {
                            selectedIds.clear();
                            renderChips();
                            renderSplitSection();
                        }
                    }, 'Clear')
                ])
            ]),
            chipsContainer
        ]),
        splitTabsContainer,
        splitInputsContainer,
        splitPreviewContainer,
        el('div', { className: 'form-group', style: { marginTop: '0.75rem' } }, [
            el('label', { className: 'form-label', for: 'exp-notes' }, 'Notes'),
            notesInput
        ]),
        el('div', { className: 'modal-footer', style: { margin: '0.75rem -1.2rem -1.15rem' } }, [
            cancelBtn,
            submitBtn
        ])
    ]);

    openModal({
        title: isEdit ? 'Edit Expense' : 'Add Expense',
        body: formEl,
        wide: true
    });
}
