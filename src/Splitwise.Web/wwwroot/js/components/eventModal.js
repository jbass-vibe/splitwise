import { api } from '../api.js';
import { el, clearEl, getInitials } from '../formatters.js';
import { openModal, closeModal } from './modal.js';
import { showToast } from './toast.js';

const FALLBACK_CURRENCIES = [
    { code: 'USD', symbol: '$', name: 'US Dollar', decimalPlaces: 2 },
    { code: 'EUR', symbol: '€', name: 'Euro', decimalPlaces: 2 },
    { code: 'GBP', symbol: '£', name: 'British Pound', decimalPlaces: 2 },
    { code: 'JPY', symbol: '¥', name: 'Japanese Yen', decimalPlaces: 0 },
    { code: 'CAD', symbol: 'CA$', name: 'Canadian Dollar', decimalPlaces: 2 },
    { code: 'MXN', symbol: 'MX$', name: 'Mexican Peso', decimalPlaces: 2 }
];

export async function openEventModal({ event = null, appState = null, onSaved = null } = {}) {
    const isEdit = Boolean(event && event.eventId);

    let currencies = Array.isArray(appState?.currencies) && appState.currencies.length > 0
        ? appState.currencies
        : FALLBACK_CURRENCIES;

    let allAttendees = [];
    let eventDetail = event;

    try {
        const tasks = [api.getAttendees(false)];
        if (isEdit) {
            tasks.push(api.getEvent(event.eventId));
        }
        if (currencies === FALLBACK_CURRENCIES) {
            tasks.push(api.getCurrencies());
        }

        const results = await Promise.all(tasks);
        allAttendees = Array.isArray(results[0]) ? results[0] : [];
        let idx = 1;
        if (isEdit) {
            eventDetail = results[idx++] || event;
        }
        if (currencies === FALLBACK_CURRENCIES && Array.isArray(results[idx])) {
            currencies = results[idx];
        }
    } catch (err) {
        showToast(err.message || 'Failed to load event form data.', 'error');
        return;
    }

    const initialEventAttendees = new Map();
    if (isEdit && Array.isArray(eventDetail?.attendees)) {
        for (const ea of eventDetail.attendees) {
            initialEventAttendees.set(ea.attendeeId, {
                attendeeId: ea.attendeeId,
                isDefaultParticipant: Boolean(ea.isDefaultParticipant)
            });
        }
    }

    // State for attendee checklist: Map<attendeeId, { attendee, selected, isDefaultParticipant }>
    const attendeeMap = new Map();
    for (const a of allAttendees) {
        const existing = initialEventAttendees.get(a.attendeeId);
        attendeeMap.set(a.attendeeId, {
            attendee: a,
            selected: isEdit ? Boolean(existing) : false,
            isDefaultParticipant: existing ? existing.isDefaultParticipant : true
        });
    }

    // Ensure any attendee already on the event (even if archived) appears in the checklist
    if (isEdit && Array.isArray(eventDetail?.attendees)) {
        for (const ea of eventDetail.attendees) {
            if (!attendeeMap.has(ea.attendeeId)) {
                attendeeMap.set(ea.attendeeId, {
                    attendee: ea,
                    selected: true,
                    isDefaultParticipant: Boolean(ea.isDefaultParticipant)
                });
            }
        }
    }

    const nameInput = el('input', {
        type: 'text',
        className: 'form-control',
        id: 'event-modal-name',
        required: true,
        maxLength: 120,
        placeholder: 'e.g., Tokyo Trip 2026',
        value: eventDetail?.name || ''
    });

    const descInput = el('textarea', {
        className: 'form-control',
        id: 'event-modal-desc',
        rows: 2,
        maxLength: 500,
        placeholder: 'Optional notes or trip summary'
    });
    descInput.value = eventDetail?.description || '';

    const startDateInput = el('input', {
        type: 'date',
        className: 'form-control',
        id: 'event-modal-start',
        value: eventDetail?.startDate ? String(eventDetail.startDate).slice(0, 10) : ''
    });

    const endDateInput = el('input', {
        type: 'date',
        className: 'form-control',
        id: 'event-modal-end',
        value: eventDetail?.endDate ? String(eventDetail.endDate).slice(0, 10) : ''
    });

    const selectedCurrency = (eventDetail?.defaultCurrencyCode || 'USD').toUpperCase();
    const currencySelect = el('select', {
        className: 'form-select',
        id: 'event-modal-currency'
    }, currencies.map((c) => el('option', {
        value: c.code,
        selected: c.code === selectedCurrency
    }, `${c.code} (${c.symbol}) — ${c.name}`)));

    const rateInput = el('input', {
        type: 'number',
        className: 'form-control',
        id: 'event-modal-rate',
        step: 'any',
        min: '0.000001',
        placeholder: 'Optional (1 unit = X USD)',
        value: eventDetail?.defaultExchangeRateToUsd != null ? String(eventDetail.defaultExchangeRateToUsd) : ''
    });

    function syncRateFieldState() {
        const isUsd = currencySelect.value === 'USD';
        rateInput.disabled = isUsd;
        if (isUsd) {
            rateInput.value = '';
            rateInput.placeholder = '1.0 (Base USD)';
        } else {
            rateInput.placeholder = 'Optional (1 unit = X USD)';
        }
    }
    currencySelect.addEventListener('change', syncRateFieldState);
    syncRateFieldState();

    const statusSelect = isEdit
        ? el('select', { className: 'form-select', id: 'event-modal-status' }, [
            el('option', { value: 'Active', selected: (eventDetail?.status || 'Active') === 'Active' }, 'Active'),
            el('option', { value: 'Settled', selected: eventDetail?.status === 'Settled' }, 'Settled'),
            el('option', { value: 'Archived', selected: eventDetail?.status === 'Archived' }, 'Archived')
        ])
        : null;

    const guestVisibleInput = el('input', {
        type: 'checkbox',
        id: 'event-modal-guest-visible',
        checked: isEdit ? Boolean(eventDetail?.isGuestVisible) : true
    });

    const checklistContainer = el('div', {
        style: {
            display: 'flex',
            flexDirection: 'column',
            gap: '0.45rem',
            maxHeight: '220px',
            overflowY: 'auto',
            padding: '0.5rem',
            border: '1px solid var(--border-color)',
            borderRadius: 'var(--radius-sm)',
            background: 'var(--bg-subtle)'
        }
    });

    function renderChecklist() {
        clearEl(checklistContainer);
        const entries = Array.from(attendeeMap.values()).sort((a, b) =>
            (a.attendee.fullName || '').localeCompare(b.attendee.fullName || '', undefined, { sensitivity: 'base' })
        );

        if (entries.length === 0) {
            checklistContainer.appendChild(
                el('p', { className: 'form-hint', style: { margin: '0.25rem 0' } }, 'No attendees yet. Use Quick Add below to create one.')
            );
            return;
        }

        for (const entry of entries) {
            const { attendee } = entry;
            const includeCheckbox = el('input', {
                type: 'checkbox',
                checked: entry.selected,
                onChange: (e) => {
                    entry.selected = e.target.checked;
                    defaultCheckbox.disabled = !entry.selected;
                }
            });

            const defaultCheckbox = el('input', {
                type: 'checkbox',
                checked: entry.isDefaultParticipant,
                disabled: !entry.selected,
                onChange: (e) => {
                    entry.isDefaultParticipant = e.target.checked;
                }
            });

            const row = el('div', {
                style: {
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'space-between',
                    gap: '0.5rem',
                    padding: '0.35rem 0.5rem',
                    background: 'var(--bg-surface)',
                    borderRadius: 'var(--radius-sm)',
                    border: '1px solid var(--border-color)'
                }
            }, [
                el('label', { className: 'form-check', style: { flex: '1', minWidth: 0 } }, [
                    includeCheckbox,
                    el('span', {
                        className: 'avatar avatar-sm',
                        style: { backgroundColor: attendee.avatarColor || '#2563EB' }
                    }, getInitials(attendee.fullName)),
                    el('span', { style: { fontWeight: '600', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' } }, attendee.fullName),
                    attendee.nickname ? el('span', { className: 'form-hint' }, `(${attendee.nickname})`) : null
                ]),
                el('label', {
                    className: 'toggle-switch',
                    title: 'Auto-select as participant on new expenses'
                }, [
                    defaultCheckbox,
                    el('span', { className: 'form-hint', style: { fontWeight: '600' } }, 'Default')
                ])
            ]);

            checklistContainer.appendChild(row);
        }
    }

    renderChecklist();

    // Inline Quick-Add Attendee
    const quickNameInput = el('input', {
        type: 'text',
        className: 'form-control',
        placeholder: 'Full name',
        maxLength: 80
    });
    const quickHandleInput = el('input', {
        type: 'text',
        className: 'form-control',
        placeholder: 'Payment handle (optional)',
        maxLength: 80
    });
    const quickAddBtn = el('button', {
        type: 'button',
        className: 'btn btn-secondary btn-sm',
        onClick: async () => {
            const fullName = quickNameInput.value.trim();
            if (!fullName) {
                showToast('Enter an attendee name to quick-add.', 'warning');
                quickNameInput.focus();
                return;
            }
            const paymentHandle = quickHandleInput.value.trim() || null;
            quickAddBtn.disabled = true;
            try {
                if (isEdit) {
                    const added = await api.addEventAttendee(eventDetail.eventId, {
                        attendeeId: null,
                        newAttendeeFullName: fullName,
                        newAttendeeNickname: null,
                        newAttendeePaymentHandle: paymentHandle,
                        isDefaultParticipant: true
                    });
                    initialEventAttendees.set(added.attendeeId, {
                        attendeeId: added.attendeeId,
                        isDefaultParticipant: Boolean(added.isDefaultParticipant)
                    });
                    attendeeMap.set(added.attendeeId, {
                        attendee: added,
                        selected: true,
                        isDefaultParticipant: Boolean(added.isDefaultParticipant)
                    });
                } else {
                    const created = await api.createAttendee({
                        fullName,
                        nickname: null,
                        avatarColor: null,
                        paymentHandle,
                        notes: null,
                        isSelf: false
                    });
                    attendeeMap.set(created.attendeeId, {
                        attendee: created,
                        selected: true,
                        isDefaultParticipant: true
                    });
                }
                quickNameInput.value = '';
                quickHandleInput.value = '';
                renderChecklist();
                showToast(`Added ${fullName}.`, 'success');
            } catch (err) {
                showToast(err.message || 'Could not add attendee.', 'error');
            } finally {
                quickAddBtn.disabled = false;
            }
        }
    }, '+ Quick Add');

    const errorBox = el('div', { className: 'banner banner-danger hidden', role: 'alert' });

    const formEl = el('form', {
        id: 'event-modal-form',
        onSubmit: async (e) => {
            e.preventDefault();
            errorBox.classList.add('hidden');

            const name = nameInput.value.trim();
            if (!name) {
                errorBox.textContent = 'Event name is required.';
                errorBox.classList.remove('hidden');
                nameInput.focus();
                return;
            }

            const startDate = startDateInput.value || null;
            const endDate = endDateInput.value || null;
            if (startDate && endDate && endDate < startDate) {
                errorBox.textContent = 'End date cannot be before start date.';
                errorBox.classList.remove('hidden');
                return;
            }

            const defaultCurrencyCode = currencySelect.value || 'USD';
            let defaultExchangeRateToUsd = null;
            if (defaultCurrencyCode !== 'USD' && rateInput.value.trim() !== '') {
                const parsedRate = Number(rateInput.value);
                if (!Number.isFinite(parsedRate) || parsedRate <= 0) {
                    errorBox.textContent = 'Exchange rate must be a positive number.';
                    errorBox.classList.remove('hidden');
                    rateInput.focus();
                    return;
                }
                defaultExchangeRateToUsd = parsedRate;
            }

            const description = descInput.value.trim() || null;
            const isGuestVisible = Boolean(guestVisibleInput.checked);

            saveBtn.disabled = true;
            saveBtn.textContent = isEdit ? 'Saving…' : 'Creating…';

            try {
                if (isEdit) {
                    await api.updateEvent(eventDetail.eventId, {
                        name,
                        description,
                        startDate,
                        endDate,
                        status: statusSelect ? statusSelect.value : (eventDetail.status || 'Active'),
                        defaultCurrencyCode,
                        defaultExchangeRateToUsd,
                        isGuestVisible
                    });

                    // Sync attendees
                    const warnings = [];
                    for (const entry of attendeeMap.values()) {
                        const aid = entry.attendee.attendeeId;
                        const wasInEvent = initialEventAttendees.has(aid);
                        const prevDefault = initialEventAttendees.get(aid)?.isDefaultParticipant;

                        if (entry.selected && !wasInEvent) {
                            await api.addEventAttendee(eventDetail.eventId, {
                                attendeeId: aid,
                                isDefaultParticipant: entry.isDefaultParticipant
                            });
                        } else if (!entry.selected && wasInEvent) {
                            try {
                                await api.removeEventAttendee(eventDetail.eventId, aid);
                            } catch (remErr) {
                                warnings.push(`${entry.attendee.fullName}: ${remErr.message || 'cannot remove'}`);
                            }
                        } else if (entry.selected && wasInEvent && entry.isDefaultParticipant !== prevDefault) {
                            await api.updateEventAttendeeDefault(eventDetail.eventId, aid, entry.isDefaultParticipant);
                        }
                    }

                    closeModal();
                    showToast('Event updated.', 'success');
                    if (warnings.length > 0) {
                        showToast(`Some attendees could not be removed: ${warnings.join('; ')}`, 'warning', 5500);
                    }
                } else {
                    const initialAttendees = Array.from(attendeeMap.values())
                        .filter((entry) => entry.selected)
                        .map((entry) => ({
                            attendeeId: entry.attendee.attendeeId,
                            newAttendeeFullName: null,
                            newAttendeeNickname: null,
                            newAttendeePaymentHandle: null,
                            isDefaultParticipant: entry.isDefaultParticipant
                        }));

                    await api.createEvent({
                        name,
                        description,
                        startDate,
                        endDate,
                        defaultCurrencyCode,
                        defaultExchangeRateToUsd,
                        isGuestVisible,
                        initialAttendees
                    });

                    closeModal();
                    showToast('Event created.', 'success');
                }

                if (typeof onSaved === 'function') {
                    await onSaved();
                }
            } catch (err) {
                errorBox.textContent = err.message || 'Failed to save event.';
                errorBox.classList.remove('hidden');
            } finally {
                saveBtn.disabled = false;
                saveBtn.textContent = isEdit ? 'Save Changes' : 'Create Event';
            }
        }
    }, [
        errorBox,
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label', for: 'event-modal-name' }, 'Event Name *'),
            nameInput
        ]),
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label', for: 'event-modal-desc' }, 'Description'),
            descInput
        ]),
        el('div', { className: 'form-row' }, [
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'event-modal-start' }, 'Start Date'),
                startDateInput
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'event-modal-end' }, 'End Date'),
                endDateInput
            ])
        ]),
        el('div', { className: 'form-row' }, [
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'event-modal-currency' }, 'Default Currency'),
                currencySelect
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'event-modal-rate' }, 'Default USD Rate (Optional)'),
                rateInput
            ])
        ]),
        isEdit ? el('div', { className: 'form-row' }, [
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'event-modal-status' }, 'Status'),
                statusSelect
            ]),
            el('div', { className: 'form-group', style: { justifyContent: 'center' } }, [
                el('label', { className: 'toggle-switch', style: { marginTop: '1.25rem' } }, [
                    guestVisibleInput,
                    el('span', {}, 'Visible to Guests')
                ])
            ])
        ]) : el('div', { className: 'form-group' }, [
            el('label', { className: 'toggle-switch' }, [
                guestVisibleInput,
                el('span', {}, 'Visible to Guests (uncheck to keep Admin-only while staging)')
            ])
        ]),
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label' }, 'Event Attendees & Default Split Participants'),
            el('span', { className: 'form-hint' }, 'Checked attendees are part of the event. "Default" pre-selects them on new expenses.'),
            checklistContainer
        ]),
        el('div', { className: 'form-group', style: { marginBottom: 0 } }, [
            el('label', { className: 'form-label' }, 'Quick-Add New Attendee'),
            el('div', { className: 'toolbar-group' }, [
                el('div', { style: { flex: '1', minWidth: '140px' } }, quickNameInput),
                el('div', { style: { flex: '1', minWidth: '140px' } }, quickHandleInput),
                quickAddBtn
            ])
        ])
    ]);

    const cancelBtn = el('button', {
        type: 'button',
        className: 'btn btn-secondary',
        onClick: () => closeModal()
    }, 'Cancel');

    const saveBtn = el('button', {
        type: 'submit',
        form: 'event-modal-form',
        className: 'btn btn-primary'
    }, isEdit ? 'Save Changes' : 'Create Event');

    openModal({
        title: isEdit ? `Edit Event: ${eventDetail?.name || ''}` : 'Create New Event',
        body: formEl,
        footer: [cancelBtn, saveBtn],
        wide: true
    });
}
