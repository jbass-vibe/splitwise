import { api } from '../api.js';
import {
    el,
    clearEl,
    formatMinor,
    formatUsdCents,
    formatDate,
    formatDateRange,
    getInitials
} from '../formatters.js';
import { openModal, closeModal } from '../components/modal.js';
import { showToast } from '../components/toast.js';
import { openExpenseModal } from '../components/expenseModal.js';
import { openSettlementModal } from '../components/settlementModal.js';
import { openBulkEditExpenseModal, openBulkDeleteExpensesModal } from '../components/bulkEditExpenseModal.js';

function balanceClass(cents) {
    if (cents > 0) return 'balance-positive';
    if (cents < 0) return 'balance-negative';
    return 'balance-neutral';
}

function statusBadgeClass(status) {
    if (status === 'Settled') return 'badge-success';
    if (status === 'Archived') return 'badge-neutral';
    return 'badge-info';
}

async function copyTextWithFallback(title, text) {
    let copied = false;
    if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
        try {
            await navigator.clipboard.writeText(text);
            copied = true;
            showToast('Summary copied to clipboard.', 'success');
        } catch {
            copied = false;
        }
    }

    if (!copied) {
        const textarea = el('textarea', {
            className: 'summary-box',
            readOnly: true,
            value: text
        });
        openModal({
            title,
            body: el('div', {}, [
                el('p', { className: 'form-hint', style: { marginTop: '0' } }, 'Select and copy the summary text below:'),
                textarea
            ]),
            footer: [
                el('button', {
                    type: 'button',
                    className: 'btn btn-primary',
                    onClick: () => {
                        textarea.select();
                        showToast('Text selected — press Ctrl+C / Cmd+C to copy.', 'info');
                    }
                }, 'Select All'),
                el('button', {
                    type: 'button',
                    className: 'btn btn-secondary',
                    onClick: () => closeModal()
                }, 'Close')
            ]
        });
    }
}

function openAddEventAttendeeModal({ event, onAdded }) {
    const existingSelect = el('select', { className: 'form-select', id: 'add-att-existing' }, [
        el('option', { value: '' }, 'Loading attendees…')
    ]);
    const newNameInput = el('input', {
        type: 'text',
        className: 'form-control',
        id: 'add-att-name',
        placeholder: 'e.g. Jordan Lee'
    });
    const newNickInput = el('input', {
        type: 'text',
        className: 'form-control',
        id: 'add-att-nick',
        placeholder: 'Optional'
    });
    const newHandleInput = el('input', {
        type: 'text',
        className: 'form-control',
        id: 'add-att-handle',
        placeholder: 'e.g. @jordan-lee (Venmo)'
    });
    const defaultCheck = el('input', {
        type: 'checkbox',
        id: 'add-att-default',
        checked: true
    });

    let mode = 'existing';
    const existingPanel = el('div', { className: 'form-group' }, [
        el('label', { className: 'form-label', for: 'add-att-existing' }, 'Select Existing Attendee'),
        existingSelect
    ]);
    const newPanel = el('div', { className: 'hidden' }, [
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label', for: 'add-att-name' }, 'Full Name'),
            newNameInput
        ]),
        el('div', { className: 'form-row' }, [
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'add-att-nick' }, 'Nickname'),
                newNickInput
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'add-att-handle' }, 'Payment Handle'),
                newHandleInput
            ])
        ])
    ]);

    const tabExisting = el('button', { type: 'button', className: 'tab-btn active' }, 'Existing Attendee');
    const tabNew = el('button', { type: 'button', className: 'tab-btn' }, 'Create New Attendee');

    function setMode(nextMode) {
        mode = nextMode;
        tabExisting.className = mode === 'existing' ? 'tab-btn active' : 'tab-btn';
        tabNew.className = mode === 'new' ? 'tab-btn active' : 'tab-btn';
        existingPanel.classList.toggle('hidden', mode !== 'existing');
        newPanel.classList.toggle('hidden', mode !== 'new');
    }

    tabExisting.addEventListener('click', () => setMode('existing'));
    tabNew.addEventListener('click', () => setMode('new'));

    const errorBanner = el('div', { className: 'banner banner-danger hidden' });
    const submitBtn = el('button', { type: 'submit', className: 'btn btn-primary' }, 'Add to Event');

    const formEl = el('form', {
        onSubmit: async (e) => {
            e.preventDefault();
            errorBanner.classList.add('hidden');
            const isDefaultParticipant = Boolean(defaultCheck.checked);

            let payload;
            if (mode === 'existing') {
                const selectedId = Number(existingSelect.value);
                if (!selectedId) {
                    errorBanner.textContent = 'Please select an attendee or switch to "Create New Attendee".';
                    errorBanner.classList.remove('hidden');
                    return;
                }
                payload = { attendeeId: selectedId, isDefaultParticipant };
            } else {
                const fullName = newNameInput.value.trim();
                if (!fullName) {
                    errorBanner.textContent = 'Full Name is required.';
                    errorBanner.classList.remove('hidden');
                    return;
                }
                payload = {
                    attendeeId: null,
                    newAttendeeFullName: fullName,
                    newAttendeeNickname: newNickInput.value.trim() || null,
                    newAttendeePaymentHandle: newHandleInput.value.trim() || null,
                    isDefaultParticipant
                };
            }

            submitBtn.disabled = true;
            try {
                await api.addEventAttendee(event.eventId, payload);
                showToast('Attendee added to event.', 'success');
                closeModal();
                if (typeof onAdded === 'function') {
                    await onAdded();
                }
            } catch (err) {
                errorBanner.textContent = err.message || 'Could not add attendee.';
                errorBanner.classList.remove('hidden');
            } finally {
                submitBtn.disabled = false;
            }
        }
    }, [
        errorBanner,
        el('div', { className: 'tabs' }, [tabExisting, tabNew]),
        existingPanel,
        newPanel,
        el('label', { className: 'form-check', style: { marginBottom: '0.85rem' } }, [
            defaultCheck,
            el('span', {}, 'Include by default in new expenses')
        ]),
        el('div', { className: 'modal-footer', style: { margin: '0.5rem -1.2rem -1.15rem' } }, [
            el('button', { type: 'button', className: 'btn btn-secondary', onClick: () => closeModal() }, 'Cancel'),
            submitBtn
        ])
    ]);

    openModal({ title: `Add Attendee — ${event.name}`, body: formEl });

    api.getAttendees(false).then((all) => {
        const currentIds = new Set((event.attendees || []).map((a) => a.attendeeId));
        const available = (all || []).filter((a) => !currentIds.has(a.attendeeId));
        clearEl(existingSelect);
        if (available.length === 0) {
            existingSelect.appendChild(el('option', { value: '' }, 'All global attendees are already in this event'));
            setMode('new');
        } else {
            existingSelect.appendChild(el('option', { value: '' }, 'Select an attendee…'));
            for (const att of available) {
                existingSelect.appendChild(el('option', { value: String(att.attendeeId) }, att.fullName));
            }
        }
    }).catch(() => {
        clearEl(existingSelect);
        existingSelect.appendChild(el('option', { value: '' }, 'Unable to load attendees'));
    });
}

function openDeleteExpenseModal({ eventId, expense, onDeleted }) {
    const isCsv = expense.sourceType === 'CsvImport';
    let scope = 'none';

    const scopeSelect = el('select', { className: 'form-select', id: 'del-tombstone-scope' }, [
        el('option', { value: 'none' }, 'Delete from this event only (can be re-imported later)'),
        el('option', { value: 'event' }, 'Delete & ignore in this event on future CSV uploads'),
        el('option', { value: 'global' }, 'Delete & ignore globally across ALL events')
    ]);
    scopeSelect.addEventListener('change', () => {
        scope = scopeSelect.value;
    });

    const confirmBtn = el('button', {
        type: 'button',
        className: 'btn btn-danger',
        onClick: async () => {
            confirmBtn.disabled = true;
            try {
                await api.deleteExpense(eventId, expense.expenseId, isCsv ? scope : 'none');
                showToast('Expense deleted.', 'success');
                closeModal();
                if (typeof onDeleted === 'function') {
                    await onDeleted();
                }
            } catch (err) {
                showToast(err.message || 'Failed to delete expense.', 'error');
                confirmBtn.disabled = false;
            }
        }
    }, 'Delete Expense');

    openModal({
        title: 'Delete Expense',
        body: el('div', {}, [
            el('p', { style: { marginTop: '0' } }, `Are you sure you want to delete "${expense.title}"?`),
            isCsv
                ? el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'del-tombstone-scope' }, 'CSV Re-Import Behavior'),
                    scopeSelect
                ])
                : null
        ]),
        footer: [
            el('button', { type: 'button', className: 'btn btn-secondary', onClick: () => closeModal() }, 'Cancel'),
            confirmBtn
        ]
    });
}

export async function renderEventDetailView(container, context) {
    const { appState, eventId, openAdminAuthModal } = context;
    const isAdmin = Boolean(appState?.auth?.isAdmin);
    const currencies = appState?.currencies || [];

    const state = {
        activeTab: 'expenses',
        filters: {
            search: '',
            payerAttendeeId: '',
            participantAttendeeId: '',
            category: '',
            sourceAccount: ''
        },
        sort: {
            field: 'date',
            direction: 'desc'
        },
        event: null,
        expenses: [],
        balances: null,
        settlements: [],
        exchangeRates: null,
        selectedExpenseIds: new Set()
    };

    async function loadAllData() {
        const [ev, exps, bals, settles, rates] = await Promise.all([
            api.getEvent(eventId),
            api.getEventExpenses(eventId, {}),
            api.getEventBalances(eventId),
            api.getEventSettlements(eventId),
            api.getEventExchangeRates(eventId)
        ]);
        state.event = ev;
        state.expenses = exps || [];
        state.balances = bals;
        state.settlements = settles || [];
        state.exchangeRates = rates;
    }

    try {
        await loadAllData();
    } catch (err) {
        clearEl(container);
        container.appendChild(
            el('div', { className: 'card empty-state' }, [
                el('h2', { className: 'page-title' }, err.status === 404 ? 'Event Not Found' : 'Unable to Load Event'),
                el('p', { className: 'page-subtitle' },
                    err.status === 404 && !isAdmin
                        ? 'This event either does not exist or is currently hidden from Guest Mode.'
                        : (err.message || 'An unexpected error occurred.')),
                el('div', { className: 'page-actions', style: { justifyContent: 'center', marginTop: '1rem' } }, [
                    !isAdmin
                        ? el('button', {
                            type: 'button',
                            className: 'btn btn-primary',
                            onClick: () => openAdminAuthModal()
                        }, 'Admin Sign In')
                        : null,
                    el('a', { href: '#/events', className: 'btn btn-secondary' }, 'Back to Events')
                ])
            ])
        );
        return;
    }

    function comparableAmount(exp) {
        if (exp.signedBaseUsdCents !== null && exp.signedBaseUsdCents !== undefined) {
            return exp.signedBaseUsdCents;
        }
        return exp.signedOriginalAmountMinor ?? 0;
    }

    function filteredExpenses() {
        const q = state.filters.search.trim().toLowerCase();
        const payerId = state.filters.payerAttendeeId ? Number(state.filters.payerAttendeeId) : null;
        const partId = state.filters.participantAttendeeId ? Number(state.filters.participantAttendeeId) : null;
        const cat = state.filters.category;
        const acct = state.filters.sourceAccount;

        const filtered = state.expenses.filter((exp) => {
            if (q) {
                const hay = `${exp.title} ${exp.category} ${exp.payerName} ${exp.notes || ''}`.toLowerCase();
                if (!hay.includes(q)) return false;
            }
            if (payerId && exp.payerAttendeeId !== payerId) return false;
            if (partId && !(exp.splits || []).some((s) => s.attendeeId === partId)) return false;
            if (cat && exp.category !== cat) return false;
            if (isAdmin && acct && exp.sourceAccountLabel !== acct) return false;
            return true;
        });

        const { field, direction } = state.sort;
        const dir = direction === 'asc' ? 1 : -1;

        return filtered.sort((a, b) => {
            let cmp = 0;
            if (field === 'date') {
                cmp = (a.expenseDate || '').localeCompare(b.expenseDate || '');
            } else if (field === 'title') {
                cmp = (a.title || '').localeCompare(b.title || '', undefined, { sensitivity: 'base' });
            } else if (field === 'payer') {
                cmp = (a.payerName || '').localeCompare(b.payerName || '', undefined, { sensitivity: 'base' });
            } else if (field === 'amount') {
                cmp = comparableAmount(a) - comparableAmount(b);
            }

            if (cmp !== 0) {
                return cmp * dir;
            }
            return (a.expenseId - b.expenseId) * dir;
        });
    }

    async function refreshAndRender() {
        await loadAllData();
        renderView();
    }

    function renderRateBar() {
        const rates = state.exchangeRates;
        if (!rates || !Array.isArray(rates.currencies)) {
            return null;
        }
        const foreignStats = rates.currencies.filter((c) => c.currencyCode !== 'USD');
        if (foreignStats.length === 0 && rates.totalPendingCount === 0) {
            return null;
        }

        const bannerClass = rates.totalPendingCount > 0 ? 'banner banner-warning' : 'banner banner-info';
        const items = foreignStats.map((stat) => {
            const manualInput = el('input', {
                type: 'number',
                className: 'form-control',
                style: { width: '110px', padding: '0.28rem 0.5rem', fontSize: '0.82rem' },
                min: '0.000001',
                step: 'any',
                placeholder: 'Manual rate',
                value: stat.averageRateToUsd ? String(stat.averageRateToUsd) : ''
            });

            const applyManualBtn = el('button', {
                type: 'button',
                className: 'btn btn-xs btn-secondary',
                onClick: async () => {
                    const rateVal = Number(manualInput.value);
                    if (!Number.isFinite(rateVal) || rateVal <= 0) {
                        showToast('Enter a positive exchange rate.', 'warning');
                        return;
                    }
                    applyManualBtn.disabled = true;
                    try {
                        const res = await api.applyEventExchangeRate(eventId, {
                            currencyCode: stat.currencyCode,
                            exchangeRateToUsd: rateVal,
                            useCsvAverage: false
                        });
                        showToast(`Applied ${res.appliedRateToUsd} to ${res.updatedExpenseCount} pending ${stat.currencyCode} expense(s).`, 'success');
                        await refreshAndRender();
                    } catch (err) {
                        showToast(err.message || 'Failed to apply rate.', 'error');
                        applyManualBtn.disabled = false;
                    }
                }
            }, 'Apply Manual Rate');

            const applyAvgBtn = stat.averageRateToUsd !== null && stat.averageRateToUsd !== undefined && stat.pendingCount > 0
                ? el('button', {
                    type: 'button',
                    className: 'btn btn-xs btn-primary',
                    onClick: async () => {
                        applyAvgBtn.disabled = true;
                        try {
                            const res = await api.applyEventExchangeRate(eventId, {
                                currencyCode: stat.currencyCode,
                                exchangeRateToUsd: null,
                                useCsvAverage: true
                            });
                            showToast(`Applied avg rate ${res.appliedRateToUsd} to ${res.updatedExpenseCount} ${stat.currencyCode} expense(s).`, 'success');
                            await refreshAndRender();
                        } catch (err) {
                            showToast(err.message || 'Failed to apply average rate.', 'error');
                            applyAvgBtn.disabled = false;
                        }
                    }
                }, `Apply Avg (${stat.averageRateToUsd})`)
                : null;

            return el('div', {
                style: {
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'space-between',
                    gap: '0.6rem',
                    flexWrap: 'wrap',
                    paddingTop: '0.35rem',
                    borderTop: '1px solid rgba(15, 23, 42, 0.08)'
                }
            }, [
                el('div', { style: { fontSize: '0.86rem' } }, [
                    el('strong', {}, stat.currencyCode),
                    ` — ${stat.totalCount} expense(s)`,
                    stat.averageRateToUsd ? `, Avg: ${stat.averageRateToUsd}` : '',
                    stat.pendingCount > 0
                        ? el('span', { className: 'badge badge-warning', style: { marginLeft: '0.45rem' } }, `${stat.pendingCount} pending`)
                        : el('span', { className: 'badge badge-success', style: { marginLeft: '0.45rem' } }, 'All converted')
                ]),
                stat.pendingCount > 0
                    ? el('div', { className: 'toolbar-group' }, [applyAvgBtn, manualInput, applyManualBtn])
                    : null
            ]);
        });

        return el('div', { className: bannerClass, style: { flexDirection: 'column', alignItems: 'stretch' } }, [
            el('div', { style: { display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '0.5rem', flexWrap: 'wrap' } }, [
                el('strong', {},
                    rates.totalPendingCount > 0
                        ? `⚠ ${rates.totalPendingCount} expense(s) have a Pending Exchange Rate and are excluded from USD balances until a rate is applied.`
                        : 'Multi-Currency Exchange Rates'),
                el('span', { className: 'form-hint' }, 'Rates convert foreign currencies into USD')
            ]),
            ...items
        ]);
    }

    function renderAttendeeRoster() {
        const ev = state.event;
        const attendees = ev.attendees || [];

        return el('div', { className: 'card', style: { marginBottom: '1rem' } }, [
            el('div', { className: 'card-header', style: { marginBottom: '0.6rem' } }, [
                el('div', {}, [
                    el('h3', { className: 'card-title' }, `Event Attendees (${attendees.length})`),
                    el('div', { className: 'form-hint' }, 'Click "Default" to toggle who is pre-selected on new expenses.')
                ]),
                el('button', {
                    type: 'button',
                    className: 'btn btn-sm btn-secondary',
                    onClick: () => openAddEventAttendeeModal({ event: ev, onAdded: refreshAndRender })
                }, '+ Add Attendee')
            ]),
            attendees.length === 0
                ? el('p', { className: 'form-hint', style: { margin: '0' } }, 'No attendees assigned yet.')
                : el('div', { className: 'chip-list' }, attendees.map((att) =>
                    el('div', {
                        className: att.isDefaultParticipant ? 'chip chip-active' : 'chip',
                        style: { cursor: 'default' }
                    }, [
                        el('span', {
                            className: 'avatar avatar-sm',
                            style: { backgroundColor: att.avatarColor || '#2563EB' }
                        }, getInitials(att.fullName)),
                        el('span', {}, att.fullName),
                        el('button', {
                            type: 'button',
                            className: att.isDefaultParticipant ? 'btn btn-xs btn-primary' : 'btn btn-xs btn-secondary',
                            title: 'Toggle default participant for future expenses',
                            onClick: async () => {
                                try {
                                    await api.updateEventAttendeeDefault(eventId, att.attendeeId, !att.isDefaultParticipant);
                                    await refreshAndRender();
                                } catch (err) {
                                    showToast(err.message || 'Failed to update default status.', 'error');
                                }
                            }
                        }, att.isDefaultParticipant ? 'Default ✓' : 'Optional'),
                        isAdmin
                            ? el('button', {
                                type: 'button',
                                className: 'btn btn-xs btn-ghost',
                                title: 'Remove attendee from event',
                                onClick: async () => {
                                    try {
                                        await api.removeEventAttendee(eventId, att.attendeeId);
                                        showToast(`Removed ${att.fullName}.`, 'info');
                                        await refreshAndRender();
                                    } catch (err) {
                                        showToast(err.message || 'Cannot remove attendee with existing expenses or settlements.', 'warning');
                                    }
                                }
                            }, '×')
                            : null
                    ])
                ))
        ]);
    }

    function renderExpensesTab(tabContainer) {
        const ev = state.event;
        const attendees = ev.attendees || [];
        const categories = [...new Set(state.expenses.map((e) => e.category).filter(Boolean))].sort();
        const sourceAccounts = isAdmin
            ? [...new Set(state.expenses.map((e) => e.sourceAccountLabel).filter(Boolean))].sort()
            : [];

        const searchInput = el('input', {
            type: 'search',
            className: 'form-control',
            style: { minWidth: '180px', flex: '1' },
            placeholder: 'Search title, payer, notes…',
            value: state.filters.search,
            onInput: (e) => {
                state.filters.search = e.target.value;
                renderExpenseRows();
            }
        });

        const payerSelect = el('select', {
            className: 'form-select',
            style: { width: 'auto', minWidth: '140px' },
            onChange: (e) => {
                state.filters.payerAttendeeId = e.target.value;
                renderExpenseRows();
            }
        }, [
            el('option', { value: '' }, 'All Payers'),
            ...attendees.map((a) => el('option', {
                value: String(a.attendeeId),
                selected: state.filters.payerAttendeeId === String(a.attendeeId)
            }, a.fullName))
        ]);

        const participantSelect = el('select', {
            className: 'form-select',
            style: { width: 'auto', minWidth: '150px' },
            onChange: (e) => {
                state.filters.participantAttendeeId = e.target.value;
                renderExpenseRows();
            }
        }, [
            el('option', { value: '' }, 'All Participants'),
            ...attendees.map((a) => el('option', {
                value: String(a.attendeeId),
                selected: state.filters.participantAttendeeId === String(a.attendeeId)
            }, a.fullName))
        ]);

        const categorySelect = el('select', {
            className: 'form-select',
            style: { width: 'auto', minWidth: '130px' },
            onChange: (e) => {
                state.filters.category = e.target.value;
                renderExpenseRows();
            }
        }, [
            el('option', { value: '' }, 'All Categories'),
            ...categories.map((c) => el('option', {
                value: c,
                selected: state.filters.category === c
            }, c))
        ]);

        const accountSelect = isAdmin && sourceAccounts.length > 0
            ? el('select', {
                className: 'form-select',
                style: { width: 'auto', minWidth: '160px' },
                onChange: (e) => {
                    state.filters.sourceAccount = e.target.value;
                    renderExpenseRows();
                }
            }, [
                el('option', { value: '' }, 'All Source Accounts'),
                ...sourceAccounts.map((acc) => el('option', {
                    value: acc,
                    selected: state.filters.sourceAccount === acc
                }, acc))
            ])
            : null;

        const sortSelect = el('select', {
            className: 'form-select',
            style: { width: 'auto', minWidth: '165px' },
            'aria-label': 'Sort expenses',
            onChange: (e) => {
                const [field, direction] = e.target.value.split(':');
                state.sort = { field, direction };
                renderExpenseRows();
            }
        }, [
            el('option', { value: 'date:desc' }, 'Sort: Date (Newest)'),
            el('option', { value: 'date:asc' }, 'Sort: Date (Oldest)'),
            el('option', { value: 'title:asc' }, 'Sort: Expense (A–Z)'),
            el('option', { value: 'title:desc' }, 'Sort: Expense (Z–A)'),
            el('option', { value: 'payer:asc' }, 'Sort: Paid By (A–Z)'),
            el('option', { value: 'payer:desc' }, 'Sort: Paid By (Z–A)'),
            el('option', { value: 'amount:desc' }, 'Sort: Amount (High–Low)'),
            el('option', { value: 'amount:asc' }, 'Sort: Amount (Low–High)')
        ]);
        sortSelect.value = `${state.sort.field}:${state.sort.direction}`;

        function toggleSort(field) {
            if (state.sort.field === field) {
                state.sort.direction = state.sort.direction === 'asc' ? 'desc' : 'asc';
            } else {
                const defaultDir = (field === 'date' || field === 'amount') ? 'desc' : 'asc';
                state.sort = { field, direction: defaultDir };
            }
            sortSelect.value = `${state.sort.field}:${state.sort.direction}`;
            renderExpenseRows();
        }

        function sortHeader(label, field, alignRight = false) {
            const isActive = state.sort.field === field;
            const ariaSort = isActive
                ? (state.sort.direction === 'asc' ? 'ascending' : 'descending')
                : 'none';
            const indicator = isActive
                ? (state.sort.direction === 'asc' ? '▲' : '▼')
                : '⇅';

            return el('th', {
                'aria-sort': ariaSort,
                style: alignRight ? { textAlign: 'right' } : {}
            }, el('button', {
                type: 'button',
                className: `sort-header-btn${isActive ? ' sort-header-active' : ''}${alignRight ? ' sort-header-right' : ''}`,
                onClick: () => toggleSort(field)
            }, [
                el('span', {}, label),
                el('span', { className: 'sort-indicator', 'aria-hidden': 'true' }, indicator)
            ]));
        }

        const bulkBarHost = el('div', {});
        const listHost = el('div', {});

        function renderBulkActionBar(rows) {
            clearEl(bulkBarHost);
            if (state.selectedExpenseIds.size === 0 || rows.length === 0) {
                return;
            }

            const selectedExpenses = rows.filter((r) => state.selectedExpenseIds.has(r.expenseId));
            if (selectedExpenses.length === 0) {
                return;
            }

            let totalUsdCents = 0;
            let pendingRateCount = 0;
            for (const exp of selectedExpenses) {
                if (exp.signedBaseUsdCents !== null && exp.signedBaseUsdCents !== undefined) {
                    totalUsdCents += exp.signedBaseUsdCents;
                } else {
                    pendingRateCount += 1;
                }
            }

            const summaryNodes = [
                el('strong', { className: 'bulk-action-count' }, `${selectedExpenses.length} selected`),
                el('span', { className: 'bulk-action-total amount-cell' }, `Total: ${formatUsdCents(totalUsdCents)}`)
            ];
            if (pendingRateCount > 0) {
                summaryNodes.push(
                    el('span', { className: 'badge badge-warning' }, `(+ ${pendingRateCount} pending rate)`)
                );
            }

            const actionButtons = [
                el('button', {
                    type: 'button',
                    className: 'btn btn-sm btn-primary',
                    onClick: () => openBulkEditExpenseModal({
                        event: state.event,
                        selectedExpenses,
                        onSaved: async () => {
                            state.selectedExpenseIds.clear();
                            await refreshAndRender();
                        }
                    })
                }, 'Bulk Edit'),
                isAdmin
                    ? el('button', {
                        type: 'button',
                        className: 'btn btn-sm btn-danger',
                        onClick: () => openBulkDeleteExpensesModal({
                            event: state.event,
                            selectedExpenses,
                            isAdmin,
                            onDeleted: async () => {
                                state.selectedExpenseIds.clear();
                                await refreshAndRender();
                            }
                        })
                    }, 'Bulk Delete')
                    : null,
                el('button', {
                    type: 'button',
                    className: 'btn btn-sm btn-secondary',
                    onClick: () => {
                        state.selectedExpenseIds.clear();
                        renderExpenseRows();
                    }
                }, 'Clear')
            ];

            bulkBarHost.appendChild(
                el('div', { className: 'bulk-action-bar', role: 'region', 'aria-label': 'Bulk expense actions' }, [
                    el('div', { className: 'bulk-action-summary' }, summaryNodes),
                    el('div', { className: 'bulk-action-buttons' }, actionButtons)
                ])
            );
        }

        function renderExpenseRows() {
            clearEl(listHost);
            const rows = filteredExpenses();
            const visibleIds = new Set(rows.map((r) => r.expenseId));
            for (const id of state.selectedExpenseIds) {
                if (!visibleIds.has(id)) {
                    state.selectedExpenseIds.delete(id);
                }
            }

            renderBulkActionBar(rows);

            if (rows.length === 0) {
                listHost.appendChild(
                    el('div', { className: 'card empty-state' }, [
                        el('p', { style: { margin: '0 0 0.75rem' } },
                            state.expenses.length === 0 ? 'No expenses recorded for this event yet.' : 'No expenses match your filters.'),
                        state.expenses.length === 0
                            ? el('button', {
                                type: 'button',
                                className: 'btn btn-primary',
                                onClick: () => openExpenseModal({
                                    event: ev,
                                    exchangeRates: state.exchangeRates,
                                    appState,
                                    onSaved: refreshAndRender
                                })
                            }, '+ Add First Expense')
                            : null
                    ])
                );
                return;
            }

            const selectedCount = rows.filter((r) => state.selectedExpenseIds.has(r.expenseId)).length;
            const selectAllCheckbox = el('input', {
                type: 'checkbox',
                'aria-label': 'Select all visible expenses',
                checked: selectedCount > 0 && selectedCount === rows.length,
                onChange: (e) => {
                    if (e.target.checked) {
                        for (const r of rows) {
                            state.selectedExpenseIds.add(r.expenseId);
                        }
                    } else {
                        for (const r of rows) {
                            state.selectedExpenseIds.delete(r.expenseId);
                        }
                    }
                    renderExpenseRows();
                }
            });
            selectAllCheckbox.indeterminate = selectedCount > 0 && selectedCount < rows.length;

            const tbody = el('tbody', {}, rows.map((exp) => {
                const origFormatted = formatMinor(exp.signedOriginalAmountMinor, exp.originalCurrencyCode, currencies);
                const usdFormatted = exp.signedBaseUsdCents !== null && exp.signedBaseUsdCents !== undefined
                    ? formatUsdCents(exp.signedBaseUsdCents)
                    : 'Pending';

                const badges = [
                    el('span', { className: 'badge badge-neutral' }, exp.category || 'General')
                ];
                if (exp.expenseType === 'Refund') {
                    badges.push(el('span', { className: 'badge badge-success' }, 'Refund'));
                }
                if (exp.rateSource === 'Pending') {
                    badges.push(el('span', { className: 'badge badge-warning' }, 'Pending Rate'));
                }
                if (isAdmin && exp.sourceAccountLabel) {
                    badges.push(el('span', { className: 'badge badge-admin' }, exp.sourceAccountLabel));
                }

                const splitNames = (exp.splits || []).map((s) => s.attendeeName).join(', ');
                const isSelected = state.selectedExpenseIds.has(exp.expenseId);

                const rowCheckbox = el('input', {
                    type: 'checkbox',
                    checked: isSelected,
                    'aria-label': `Select expense ${exp.title}`,
                    onChange: (e) => {
                        if (e.target.checked) {
                            state.selectedExpenseIds.add(exp.expenseId);
                        } else {
                            state.selectedExpenseIds.delete(exp.expenseId);
                        }
                        renderExpenseRows();
                    }
                });

                return el('tr', { className: isSelected ? 'expense-row-selected' : '' }, [
                    el('td', { className: 'col-select' }, rowCheckbox),
                    el('td', { style: { whiteSpace: 'nowrap' } }, formatDate(exp.expenseDate)),
                    el('td', {}, [
                        el('div', { style: { fontWeight: '600' } }, exp.title),
                        el('div', { className: 'chip-list', style: { marginTop: '0.25rem' } }, badges),
                        exp.notes ? el('div', { className: 'form-hint', style: { marginTop: '0.2rem' } }, exp.notes) : null
                    ]),
                    el('td', {}, exp.payerName),
                    el('td', {}, [
                        el('div', { style: { fontSize: '0.84rem', fontWeight: '500' } }, `${exp.splitMode} (${(exp.splits || []).length})`),
                        el('div', { className: 'form-hint' }, splitNames)
                    ]),
                    el('td', { className: 'amount-cell', style: { textAlign: 'right' } }, [
                        el('div', { className: exp.expenseType === 'Refund' ? 'balance-positive' : '' }, origFormatted),
                        exp.originalCurrencyCode !== 'USD'
                            ? el('div', { className: 'form-hint' }, exp.rateSource === 'Pending' ? 'Rate pending' : `≈ ${usdFormatted}`)
                            : null
                    ]),
                    el('td', { style: { textAlign: 'right', whiteSpace: 'nowrap' } }, [
                        el('div', { className: 'toolbar-group', style: { justifyContent: 'flex-end' } }, [
                            el('button', {
                                type: 'button',
                                className: 'btn btn-xs btn-secondary',
                                onClick: () => openExpenseModal({
                                    event: ev,
                                    expense: exp,
                                    exchangeRates: state.exchangeRates,
                                    appState,
                                    onSaved: refreshAndRender
                                })
                            }, 'Edit'),
                            isAdmin
                                ? el('button', {
                                    type: 'button',
                                    className: 'btn btn-xs btn-danger',
                                    onClick: () => openDeleteExpenseModal({
                                        eventId,
                                        expense: exp,
                                        onDeleted: refreshAndRender
                                    })
                                }, 'Delete')
                                : null
                        ])
                    ])
                ]);
            }));

            listHost.appendChild(
                el('div', { className: 'table-wrap' }, [
                    el('table', { className: 'data-table' }, [
                        el('thead', {}, el('tr', {}, [
                            el('th', { className: 'col-select' }, selectAllCheckbox),
                            sortHeader('Date', 'date'),
                            sortHeader('Expense', 'title'),
                            sortHeader('Paid By', 'payer'),
                            el('th', {}, 'Split'),
                            sortHeader('Amount', 'amount', true),
                            el('th', { style: { textAlign: 'right' } }, 'Actions')
                        ])),
                        tbody
                    ])
                ])
            );
        }

        tabContainer.appendChild(
            el('div', { className: 'toolbar' }, [
                searchInput,
                payerSelect,
                participantSelect,
                categorySelect,
                accountSelect,
                sortSelect
            ])
        );
        tabContainer.appendChild(bulkBarHost);
        tabContainer.appendChild(listHost);
        renderExpenseRows();
    }

    function renderBalancesTab(tabContainer) {
        const ev = state.event;
        const bals = state.balances;
        const transfers = bals?.suggestedTransfers || [];
        const rows = bals?.balances || [];

        const actionBar = el('div', { className: 'toolbar' }, [
            el('div', { className: 'toolbar-group' }, [
                el('button', {
                    type: 'button',
                    className: 'btn btn-sm btn-primary',
                    onClick: async () => {
                        try {
                            const text = await api.getEventSummaryText(eventId);
                            await copyTextWithFallback(`Text Summary — ${ev.name}`, text);
                        } catch (err) {
                            showToast(err.message || 'Failed to generate summary.', 'error');
                        }
                    }
                }, 'Copy Text Summary'),
                el('a', {
                    href: api.getEventExportCsvUrl(eventId),
                    className: 'btn btn-sm btn-secondary',
                    download: `event_${eventId}_expenses.csv`
                }, 'Export CSV')
            ]),
            el('button', {
                type: 'button',
                className: 'btn btn-sm btn-accent',
                onClick: () => openSettlementModal({
                    mode: 'event',
                    event: ev,
                    attendees: ev.attendees || [],
                    appState,
                    onSaved: refreshAndRender
                })
            }, '+ Record Settlement')
        ]);

        const transferSection = el('div', { className: 'card', style: { marginBottom: '1rem' } }, [
            el('div', { className: 'card-header' }, [
                el('h3', { className: 'card-title' }, 'Who Pays Whom (Minimum Transfers)'),
                el('span', { className: 'badge badge-info' }, `${transfers.length} transfer(s)`)
            ]),
            transfers.length === 0
                ? el('p', { className: 'form-hint', style: { margin: '0' } }, 'All settled up! No transfers needed.')
                : el('div', { style: { display: 'flex', flexDirection: 'column', gap: '0.55rem' } }, transfers.map((t) =>
                    el('div', {
                        style: {
                            display: 'flex',
                            alignItems: 'center',
                            justifyContent: 'space-between',
                            gap: '0.75rem',
                            flexWrap: 'wrap',
                            padding: '0.6rem 0.75rem',
                            background: 'var(--bg-subtle)',
                            borderRadius: 'var(--radius-sm)'
                        }
                    }, [
                        el('div', {}, [
                            el('strong', {}, t.fromAttendeeName),
                            ' → ',
                            el('strong', {}, t.toAttendeeName),
                            t.toPaymentHandle
                                ? el('span', { className: 'badge badge-neutral', style: { marginLeft: '0.45rem' } }, t.toPaymentHandle)
                                : null
                        ]),
                        el('div', { className: 'toolbar-group' }, [
                            el('span', { className: 'amount-cell balance-positive' }, formatUsdCents(t.amountUsdCents)),
                            el('button', {
                                type: 'button',
                                className: 'btn btn-xs btn-primary',
                                onClick: () => openSettlementModal({
                                    mode: 'event',
                                    event: ev,
                                    attendees: ev.attendees || [],
                                    prefill: t,
                                    appState,
                                    onSaved: refreshAndRender
                                })
                            }, 'Record Settlement')
                        ])
                    ])
                ))
        ]);

        const ledgerSection = el('div', { className: 'table-wrap' }, [
            el('table', { className: 'data-table' }, [
                el('thead', {}, el('tr', {}, [
                    el('th', {}, 'Attendee'),
                    el('th', { style: { textAlign: 'right' } }, 'Paid'),
                    el('th', { style: { textAlign: 'right' } }, 'Share'),
                    el('th', { style: { textAlign: 'right' } }, 'Sent'),
                    el('th', { style: { textAlign: 'right' } }, 'Received'),
                    el('th', { style: { textAlign: 'right' } }, 'Net Balance')
                ])),
                el('tbody', {}, rows.map((b) =>
                    el('tr', {}, [
                        el('td', {}, [
                            el('div', { style: { display: 'flex', alignItems: 'center', gap: '0.5rem' } }, [
                                el('span', {
                                    className: 'avatar avatar-sm',
                                    style: { backgroundColor: b.avatarColor || '#2563EB' }
                                }, getInitials(b.fullName)),
                                el('span', { style: { fontWeight: '600' } }, b.fullName)
                            ])
                        ]),
                        el('td', { className: 'amount-cell', style: { textAlign: 'right' } }, formatUsdCents(b.totalPaidUsdCents)),
                        el('td', { className: 'amount-cell', style: { textAlign: 'right' } }, formatUsdCents(b.totalShareUsdCents)),
                        el('td', { className: 'amount-cell', style: { textAlign: 'right' } }, formatUsdCents(b.settlementsSentUsdCents)),
                        el('td', { className: 'amount-cell', style: { textAlign: 'right' } }, formatUsdCents(b.settlementsReceivedUsdCents)),
                        el('td', {
                            className: `amount-cell ${balanceClass(b.netBalanceUsdCents)}`,
                            style: { textAlign: 'right' }
                        }, (b.netBalanceUsdCents > 0 ? '+' : '') + formatUsdCents(b.netBalanceUsdCents))
                    ])
                ))
            ])
        ]);

        tabContainer.appendChild(actionBar);
        tabContainer.appendChild(transferSection);
        tabContainer.appendChild(ledgerSection);
    }

    function renderSettlementsTab(tabContainer) {
        const ev = state.event;
        const rows = state.settlements;

        tabContainer.appendChild(
            el('div', { className: 'toolbar' }, [
                el('h3', { className: 'card-title' }, `Recorded Settlements (${rows.length})`),
                el('button', {
                    type: 'button',
                    className: 'btn btn-sm btn-primary',
                    onClick: () => openSettlementModal({
                        mode: 'event',
                        event: ev,
                        attendees: ev.attendees || [],
                        appState,
                        onSaved: refreshAndRender
                    })
                }, '+ Record Settlement')
            ])
        );

        if (rows.length === 0) {
            tabContainer.appendChild(
                el('div', { className: 'card empty-state' }, 'No settlements recorded for this event yet.')
            );
            return;
        }

        tabContainer.appendChild(
            el('div', { className: 'table-wrap' }, [
                el('table', { className: 'data-table' }, [
                    el('thead', {}, el('tr', {}, [
                        el('th', {}, 'Date'),
                        el('th', {}, 'From → To'),
                        el('th', {}, 'Method'),
                        el('th', { style: { textAlign: 'right' } }, 'Amount'),
                        isAdmin ? el('th', { style: { textAlign: 'right' } }, 'Actions') : null
                    ])),
                    el('tbody', {}, rows.map((s) =>
                        el('tr', {}, [
                            el('td', { style: { whiteSpace: 'nowrap' } }, formatDate(s.settlementDate)),
                            el('td', {}, [
                                el('strong', {}, s.fromAttendeeName),
                                ' → ',
                                el('strong', {}, s.toAttendeeName),
                                s.notes ? el('div', { className: 'form-hint' }, s.notes) : null
                            ]),
                            el('td', {}, s.paymentMethod || '—'),
                            el('td', { className: 'amount-cell', style: { textAlign: 'right' } }, [
                                el('div', {}, formatMinor(s.originalAmountMinor, s.currencyCode, currencies)),
                                s.currencyCode !== 'USD'
                                    ? el('div', { className: 'form-hint' }, `≈ ${formatUsdCents(s.baseUsdCents)}`)
                                    : null
                            ]),
                            isAdmin
                                ? el('td', { style: { textAlign: 'right', whiteSpace: 'nowrap' } }, [
                                    el('div', { className: 'toolbar-group', style: { justifyContent: 'flex-end' } }, [
                                        el('button', {
                                            type: 'button',
                                            className: 'btn btn-xs btn-secondary',
                                            onClick: () => openSettlementModal({
                                                mode: 'event',
                                                event: ev,
                                                attendees: ev.attendees || [],
                                                settlement: s,
                                                appState,
                                                onSaved: refreshAndRender
                                            })
                                        }, 'Edit'),
                                        el('button', {
                                            type: 'button',
                                            className: 'btn btn-xs btn-danger',
                                            onClick: async () => {
                                                try {
                                                    await api.deleteSettlement(s.settlementId);
                                                    showToast('Settlement deleted.', 'info');
                                                    await refreshAndRender();
                                                } catch (err) {
                                                    showToast(err.message || 'Failed to delete settlement.', 'error');
                                                }
                                            }
                                        }, 'Delete')
                                    ])
                                ])
                                : null
                        ])
                    ))
                ])
            ])
        );
    }

    function renderView() {
        clearEl(container);
        const ev = state.event;

        const headerActions = [
            el('button', {
                type: 'button',
                className: 'btn btn-primary',
                onClick: () => openExpenseModal({
                    event: ev,
                    exchangeRates: state.exchangeRates,
                    appState,
                    onSaved: refreshAndRender
                })
            }, '+ Add Expense')
        ];

        if (isAdmin) {
            headerActions.push(
                el('a', {
                    href: `#/events/${eventId}/import`,
                    className: 'btn btn-accent'
                }, 'Import CSV')
            );
            headerActions.push(
                el('button', {
                    type: 'button',
                    className: 'btn btn-secondary',
                    onClick: async () => {
                        try {
                            const mod = await import('../components/eventModal.js');
                            if (typeof mod.openEventModal === 'function') {
                                mod.openEventModal({
                                    event: ev,
                                    appState,
                                    onSaved: refreshAndRender
                                });
                                return;
                            }
                        } catch {
                            // eventModal.js comes from parallel CP-10
                        }
                        showToast('Event editor modal is not available yet.', 'info');
                    }
                }, 'Edit Event')
            );
        }

        const header = el('div', { className: 'page-header' }, [
            el('div', {}, [
                el('div', { style: { marginBottom: '0.35rem' } }, [
                    el('a', { href: '#/events', className: 'form-hint' }, '← Back to Events')
                ]),
                el('div', { style: { display: 'flex', alignItems: 'center', gap: '0.55rem', flexWrap: 'wrap' } }, [
                    el('h1', { className: 'page-title' }, ev.name),
                    el('span', { className: `badge ${statusBadgeClass(ev.status)}` }, ev.status),
                    el('span', { className: 'badge badge-neutral' }, ev.defaultCurrencyCode),
                    el('span', { className: ev.isGuestVisible ? 'badge badge-success' : 'badge badge-admin' },
                        ev.isGuestVisible ? 'Guest Visible' : 'Hidden (Admin Only)')
                ]),
                el('p', { className: 'page-subtitle' }, [
                    formatDateRange(ev.startDate, ev.endDate),
                    ev.description ? ` · ${ev.description}` : ''
                ])
            ]),
            el('div', { className: 'page-actions' }, headerActions)
        ]);

        const statGrid = el('div', { className: 'stat-grid' }, [
            el('div', { className: 'stat-card' }, [
                el('div', { className: 'stat-label' }, 'Total Spend (USD)'),
                el('div', { className: 'stat-value' }, formatUsdCents(ev.totalSpendUsdCents))
            ]),
            el('div', { className: 'stat-card' }, [
                el('div', { className: 'stat-label' }, 'Expenses'),
                el('div', { className: 'stat-value' }, String(ev.expenseCount))
            ]),
            el('div', { className: 'stat-card' }, [
                el('div', { className: 'stat-label' }, 'Attendees'),
                el('div', { className: 'stat-value' }, String((ev.attendees || []).length))
            ]),
            el('div', { className: 'stat-card' }, [
                el('div', { className: 'stat-label' }, 'Pending Rates'),
                el('div', {
                    className: `stat-value ${ev.pendingRateCount > 0 ? 'balance-negative' : 'balance-positive'}`
                }, String(ev.pendingRateCount))
            ])
        ]);

        const tabsBar = el('div', { className: 'tabs' }, [
            el('button', {
                type: 'button',
                className: state.activeTab === 'expenses' ? 'tab-btn active' : 'tab-btn',
                onClick: () => { state.activeTab = 'expenses'; renderView(); }
            }, `Expenses (${state.expenses.length})`),
            el('button', {
                type: 'button',
                className: state.activeTab === 'balances' ? 'tab-btn active' : 'tab-btn',
                onClick: () => { state.activeTab = 'balances'; renderView(); }
            }, 'Balances & Who Pays Whom'),
            el('button', {
                type: 'button',
                className: state.activeTab === 'settlements' ? 'tab-btn active' : 'tab-btn',
                onClick: () => { state.activeTab = 'settlements'; renderView(); }
            }, `Settlements (${state.settlements.length})`)
        ]);

        const tabContent = el('div', {});
        if (state.activeTab === 'expenses') {
            renderExpensesTab(tabContent);
        } else if (state.activeTab === 'balances') {
            renderBalancesTab(tabContent);
        } else {
            renderSettlementsTab(tabContent);
        }

        container.appendChild(header);
        container.appendChild(statGrid);
        container.appendChild(renderAttendeeRoster());
        const rateBar = renderRateBar();
        if (rateBar) {
            container.appendChild(rateBar);
        }
        container.appendChild(tabsBar);
        container.appendChild(tabContent);
    }

    renderView();
}
