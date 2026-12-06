import { api } from '../api.js';
import { el, getDecimalPlaces, fromMinorUnits } from '../formatters.js';
import { openModal, closeModal } from './modal.js';
import { showToast } from './toast.js';

const PAYMENT_METHODS = ['Venmo', 'Zelle', 'Cash', 'Bank Transfer', 'PayPal', 'Check'];

function todayIsoDate() {
    return new Date().toISOString().slice(0, 10);
}

export function openSettlementModal({
    mode = 'event',
    event = null,
    attendees = [],
    prefill = null,
    settlement = null,
    appState,
    onSaved
}) {
    const isEdit = Boolean(settlement);
    const currencies = appState?.currencies || [];

    if (!Array.isArray(attendees) || attendees.length < 2) {
        showToast('At least two attendees are required to record a settlement.', 'warning');
        return;
    }

    const initialCurrency = settlement?.currencyCode || 'USD';
    const initialDecimals = getDecimalPlaces(initialCurrency, currencies);

    let initialAmount = '';
    if (settlement) {
        initialAmount = String(fromMinorUnits(settlement.originalAmountMinor, initialCurrency, currencies));
    } else if (prefill && prefill.amountUsdCents > 0) {
        initialAmount = (prefill.amountUsdCents / 100).toFixed(2);
    }

    const initialFromId = settlement?.fromAttendeeId ?? prefill?.fromAttendeeId ?? attendees[0].attendeeId;
    const defaultTo = attendees.find((a) => a.attendeeId !== initialFromId) || attendees[1];
    const initialToId = settlement?.toAttendeeId ?? prefill?.toAttendeeId ?? defaultTo.attendeeId;

    const fromSelect = el('select', { className: 'form-select', id: 'settle-from' },
        attendees.map((a) =>
            el('option', {
                value: String(a.attendeeId),
                selected: a.attendeeId === initialFromId
            }, a.fullName)
        )
    );

    const toSelect = el('select', { className: 'form-select', id: 'settle-to' },
        attendees.map((a) =>
            el('option', {
                value: String(a.attendeeId),
                selected: a.attendeeId === initialToId
            }, a.paymentHandle ? `${a.fullName} (${a.paymentHandle})` : a.fullName)
        )
    );

    const amountInput = el('input', {
        type: 'number',
        className: 'form-control',
        id: 'settle-amount',
        required: true,
        min: initialDecimals === 0 ? '1' : '0.01',
        step: initialDecimals === 0 ? '1' : '0.01',
        placeholder: '0.00',
        value: initialAmount
    });

    const currencySelect = el('select', { className: 'form-select', id: 'settle-currency' },
        (currencies.length > 0 ? currencies : [{ code: 'USD', name: 'US Dollar' }]).map((c) =>
            el('option', {
                value: c.code,
                selected: c.code === initialCurrency
            }, `${c.code} — ${c.name || c.code}`)
        )
    );

    const rateInput = el('input', {
        type: 'number',
        className: 'form-control',
        id: 'settle-rate',
        min: '0.000001',
        step: 'any',
        placeholder: 'e.g. 1.085',
        value: settlement?.exchangeRateToUsd ? String(settlement.exchangeRateToUsd) : ''
    });

    const rateGroup = el('div', { className: 'form-group' }, [
        el('label', { className: 'form-label', for: 'settle-rate' }, 'Exchange Rate to USD (1 Foreign = ? USD)'),
        rateInput,
        el('div', { className: 'form-hint' }, 'Required when recording a non-USD settlement.')
    ]);

    const dateInput = el('input', {
        type: 'date',
        className: 'form-control',
        id: 'settle-date',
        required: true,
        value: settlement?.settlementDate ? settlement.settlementDate.slice(0, 10) : todayIsoDate()
    });

    const methodDatalist = el('datalist', { id: 'settle-method-list' },
        PAYMENT_METHODS.map((m) => el('option', { value: m }))
    );

    const methodInput = el('input', {
        type: 'text',
        className: 'form-control',
        id: 'settle-method',
        list: 'settle-method-list',
        placeholder: 'e.g. Venmo, Zelle, Cash',
        value: settlement?.paymentMethod || ''
    });

    const notesInput = el('textarea', {
        className: 'form-control',
        id: 'settle-notes',
        rows: '2',
        placeholder: 'Optional notes…',
        value: settlement?.notes || ''
    });

    const errorBanner = el('div', { className: 'banner banner-danger hidden' });

    function updateCurrencyUi() {
        const curr = currencySelect.value;
        const decimals = getDecimalPlaces(curr, currencies);
        amountInput.min = decimals === 0 ? '1' : '0.01';
        amountInput.step = decimals === 0 ? '1' : '0.01';
        if (curr === 'USD') {
            rateGroup.classList.add('hidden');
        } else {
            rateGroup.classList.remove('hidden');
        }
    }

    currencySelect.addEventListener('change', updateCurrencyUi);
    updateCurrencyUi();

    const submitBtn = el('button', { type: 'submit', className: 'btn btn-primary' }, isEdit ? 'Save Settlement' : 'Record Settlement');
    const cancelBtn = el('button', {
        type: 'button',
        className: 'btn btn-secondary',
        onClick: () => closeModal()
    }, 'Cancel');

    const formEl = el('form', {
        onSubmit: async (e) => {
            e.preventDefault();
            errorBanner.classList.add('hidden');

            const fromAttendeeId = Number(fromSelect.value);
            const toAttendeeId = Number(toSelect.value);
            const originalAmountMajor = Number(amountInput.value);
            const currencyCode = currencySelect.value;
            const settlementDate = dateInput.value;

            if (fromAttendeeId === toAttendeeId) {
                errorBanner.textContent = 'Payer and recipient must be different people.';
                errorBanner.classList.remove('hidden');
                return;
            }
            if (!Number.isFinite(originalAmountMajor) || originalAmountMajor <= 0) {
                errorBanner.textContent = 'Amount must be greater than zero.';
                errorBanner.classList.remove('hidden');
                return;
            }
            if (!settlementDate) {
                errorBanner.textContent = 'Settlement date is required.';
                errorBanner.classList.remove('hidden');
                return;
            }

            let exchangeRateToUsd = 1.0;
            if (currencyCode !== 'USD') {
                const parsedRate = Number(rateInput.value);
                if (!Number.isFinite(parsedRate) || parsedRate <= 0) {
                    errorBanner.textContent = 'A positive exchange rate to USD is required for non-USD settlements.';
                    errorBanner.classList.remove('hidden');
                    return;
                }
                exchangeRateToUsd = parsedRate;
            }

            const payload = {
                fromAttendeeId,
                toAttendeeId,
                settlementDate,
                currencyCode,
                originalAmountMajor,
                exchangeRateToUsd,
                paymentMethod: methodInput.value.trim() || null,
                notes: notesInput.value.trim() || null
            };

            submitBtn.disabled = true;
            try {
                if (isEdit) {
                    await api.updateSettlement(settlement.settlementId, payload);
                    showToast('Settlement updated.', 'success');
                } else if (mode === 'global') {
                    await api.createGlobalSettlement(payload);
                    showToast('Global settlement recorded.', 'success');
                } else {
                    await api.createEventSettlement(event.eventId, payload);
                    showToast('Settlement recorded.', 'success');
                }
                closeModal();
                if (typeof onSaved === 'function') {
                    await onSaved();
                }
            } catch (err) {
                errorBanner.textContent = err.message || 'Failed to save settlement.';
                errorBanner.classList.remove('hidden');
            } finally {
                submitBtn.disabled = false;
            }
        }
    }, [
        errorBanner,
        el('div', { className: 'form-row' }, [
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'settle-from' }, 'From (Paid By)'),
                fromSelect
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'settle-to' }, 'To (Paid To)'),
                toSelect
            ])
        ]),
        el('div', { className: 'form-row' }, [
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'settle-amount' }, 'Amount'),
                amountInput
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'settle-currency' }, 'Currency'),
                currencySelect
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'settle-date' }, 'Date'),
                dateInput
            ])
        ]),
        rateGroup,
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label', for: 'settle-method' }, 'Payment Method'),
            methodInput,
            methodDatalist
        ]),
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label', for: 'settle-notes' }, 'Notes'),
            notesInput
        ]),
        el('div', { className: 'modal-footer', style: { margin: '0.75rem -1.2rem -1.15rem' } }, [
            cancelBtn,
            submitBtn
        ])
    ]);

    const modalTitle = isEdit
        ? 'Edit Settlement'
        : (mode === 'global' ? 'Record Global Settlement' : `Record Settlement — ${event?.name || 'Event'}`);

    openModal({
        title: modalTitle,
        body: formEl
    });
}
