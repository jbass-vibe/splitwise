import { api } from '../api.js';
import {
    el,
    clearEl,
    formatMinor,
    formatUsdCents,
    formatDateRange,
    fromMinorUnits
} from '../formatters.js';
import { showToast } from '../components/toast.js';

function parseIsoDayUtc(iso) {
    if (!iso || typeof iso !== 'string') {
        return null;
    }
    const m = /^(\d{4})-(\d{2})-(\d{2})/.exec(iso.trim());
    if (!m) {
        return null;
    }
    return Date.UTC(Number(m[1]), Number(m[2]) - 1, Number(m[3]));
}

function isOutsideEventDates(txDateStr, startDateStr, endDateStr, bufferDays = 2) {
    if (!startDateStr && !endDateStr) {
        return false;
    }
    const txMs = parseIsoDayUtc(txDateStr);
    if (txMs === null) {
        return false;
    }
    const bufMs = bufferDays * 86400000;
    const startMs = parseIsoDayUtc(startDateStr);
    const endMs = parseIsoDayUtc(endDateStr);
    if (startMs !== null && txMs < startMs - bufMs) {
        return true;
    }
    if (endMs !== null && txMs > endMs + bufMs) {
        return true;
    }
    return false;
}

function getStorageKey(eventId) {
    return `splitwise_staging_${eventId}`;
}

export async function renderCsvImportView(container, context) {
    const { appState, navigate, openAdminAuthModal, getCurrencyInfo, eventId } = context;

    if (!appState?.auth?.isAdmin) {
        clearEl(container);
        container.appendChild(
            el('div', { className: 'card empty-state' }, [
                el('h2', { className: 'page-title' }, 'Admin CSV Import'),
                el('p', { className: 'page-subtitle' }, 'Administrator sign-in is required to stage and import credit card CSVs.'),
                el('div', { className: 'page-actions', style: { justifyContent: 'center', marginTop: '1rem' } }, [
                    el('button', {
                        type: 'button',
                        className: 'btn btn-primary',
                        onClick: () => openAdminAuthModal()
                    }, 'Admin Sign In'),
                    el('a', { href: `#/events/${eventId}`, className: 'btn btn-secondary' }, 'Back to Event')
                ])
            ])
        );
        return;
    }

    let eventDetail = null;
    let importAccounts = [];
    let globalAttendees = [];

    try {
        const [ev, accounts, attendees] = await Promise.all([
            api.getEvent(eventId),
            api.getImportAccounts(),
            api.getAttendees(false)
        ]);
        eventDetail = ev;
        importAccounts = Array.isArray(accounts) ? accounts : [];
        globalAttendees = Array.isArray(attendees) ? attendees : [];
    } catch (err) {
        clearEl(container);
        container.appendChild(
            el('div', { className: 'card empty-state' }, [
                el('h2', { className: 'page-title' }, 'Unable to Load Event'),
                el('p', { className: 'page-subtitle' }, err?.message || 'Could not load event for CSV import.'),
                el('a', { href: '#/events', className: 'btn btn-secondary', style: { marginTop: '1rem' } }, 'Back to Events')
            ])
        );
        return;
    }

    // Build attendee pool (prefer event attendees first, plus any global attendees)
    const eventAttendees = Array.isArray(eventDetail.attendees) ? eventDetail.attendees : [];
    const attendeeMap = new Map();
    for (const ea of eventAttendees) {
        attendeeMap.set(ea.attendeeId, {
            attendeeId: ea.attendeeId,
            fullName: ea.fullName,
            nickname: ea.nickname,
            isDefaultParticipant: Boolean(ea.isDefaultParticipant)
        });
    }
    for (const ga of globalAttendees) {
        if (!attendeeMap.has(ga.attendeeId)) {
            attendeeMap.set(ga.attendeeId, {
                attendeeId: ga.attendeeId,
                fullName: ga.fullName,
                nickname: ga.nickname,
                isDefaultParticipant: false
            });
        }
    }
    const allAttendees = Array.from(attendeeMap.values());
    const participantPool = eventAttendees.length > 0 ? eventAttendees : allAttendees;

    const state = {
        session: null,
        rows: [],
        undoStack: [],
        filterEventDatesOnly: Boolean(eventDetail.startDate || eventDetail.endDate),
        searchText: '',
        minAmount: '',
        maxAmount: '',
        showRemovedDrawer: false,
        selectedFiles: [],
        committing: false
    };

    function hydrateSession(session) {
        state.session = session;
        state.undoStack = [];
        state.showRemovedDrawer = false;
        try {
            sessionStorage.setItem(getStorageKey(eventId), session.stagingSessionId);
        } catch {
            // Ignore storage errors
        }

        state.rows = (session.candidates || []).map((c) => {
            const outsideDates = isOutsideEventDates(
                c.transactionDate,
                eventDetail.startDate,
                eventDetail.endDate,
                2
            );
            const participantIds = (c.splits || []).map((s) => s.attendeeId);
            return {
                candidateId: c.candidateId,
                transactionDate: c.transactionDate,
                rawDescription: c.rawDescription || '',
                title: c.cleanedTitle || c.rawDescription || 'Untitled',
                category: c.category || 'General',
                classification: c.classification || 'Expense',
                currencyCode: c.originalCurrencyCode || 'USD',
                signedOriginalAmountMinor: c.signedOriginalAmountMinor,
                exchangeRateToUsd: c.exchangeRateToUsd,
                rateSource: c.rateSource || 'Pending',
                signedBaseUsdCents: c.signedBaseUsdCents,
                isAlreadyImportedInCurrentEvent: Boolean(c.isAlreadyImportedInCurrentEvent),
                alreadyImportedOtherEventName: c.alreadyImportedOtherEventName || null,
                isTombstoned: Boolean(c.isTombstoned),
                isPotentialCollision: Boolean(c.isPotentialCollision),
                isIncludedByDefault: Boolean(c.isIncludedByDefault),
                isOutsideEventDates: outsideDates,
                payerAttendeeId: c.payerAttendeeId || session.defaultPayerAttendeeId,
                splitMode: c.splitMode || 'Equal',
                participantIds: participantIds.length > 0
                    ? participantIds
                    : participantPool.filter((a) => a.isDefaultParticipant).map((a) => a.attendeeId),
                kept: Boolean(c.isIncludedByDefault),
                tombstoneGlobally: false
            };
        });
    }

    // Resume persisted staging session if present
    try {
        const savedSid = sessionStorage.getItem(getStorageKey(eventId));
        if (savedSid) {
            const existing = await api.getStagingSession(eventId, savedSid);
            if (existing) {
                hydrateSession(existing);
            }
        }
    } catch {
        try {
            sessionStorage.removeItem(getStorageKey(eventId));
        } catch {
            // Ignore
        }
    }

    const contentSlot = el('div');

    function computeRowUsdCents(row) {
        if (row.currencyCode === 'USD') {
            return row.signedOriginalAmountMinor;
        }
        const rate = Number(row.exchangeRateToUsd);
        if (!Number.isFinite(rate) || rate <= 0) {
            return null;
        }
        const decimals = getCurrencyInfo(row.currencyCode).decimalPlaces ?? 2;
        const major = row.signedOriginalAmountMinor / (10 ** decimals);
        return Math.round(major * rate * 100);
    }

    function renderStep1Upload() {
        const presetSelect = el('select', { id: 'csv-preset-select', className: 'form-select' }, [
            el('option', { value: '' }, '— Custom / Manual Account —'),
            ...importAccounts.map((a) =>
                el('option', { value: String(a.importAccountId) }, `${a.accountLabel} (${a.institution})`)
            )
        ]);

        const institutionSelect = el('select', { id: 'csv-institution-select', className: 'form-select' }, [
            el('option', { value: 'Auto' }, 'Auto-Detect (Chase / Amex / Citibank)'),
            el('option', { value: 'Chase' }, 'Chase'),
            el('option', { value: 'Amex' }, 'Amex'),
            el('option', { value: 'Citibank' }, 'Citibank')
        ]);

        const accountLabelInput = el('input', {
            type: 'text',
            id: 'csv-account-label',
            className: 'form-control',
            placeholder: 'e.g. Chase Sapphire Reserve',
            required: true
        });

        const defaultPayerId = allAttendees.length > 0 ? allAttendees[0].attendeeId : '';
        const payerSelect = el('select', { id: 'csv-default-payer', className: 'form-select', required: true }, [
            ...allAttendees.map((a) =>
                el('option', {
                    value: String(a.attendeeId),
                    selected: a.attendeeId === defaultPayerId
                }, a.nickname ? `${a.fullName} (${a.nickname})` : a.fullName)
            )
        ]);

        presetSelect.addEventListener('change', () => {
            const id = Number(presetSelect.value);
            const match = importAccounts.find((a) => a.importAccountId === id);
            if (match) {
                institutionSelect.value = match.institution;
                accountLabelInput.value = match.accountLabel;
                if (match.defaultPayerAttendeeId) {
                    payerSelect.value = String(match.defaultPayerAttendeeId);
                }
            }
        });

        const fileInput = el('input', {
            type: 'file',
            accept: '.csv,text/csv',
            multiple: true,
            className: 'sr-only',
            id: 'csv-file-input'
        });

        const fileListBox = el('div', { style: { marginTop: '0.75rem' } });

        function refreshFileList() {
            clearEl(fileListBox);
            if (state.selectedFiles.length === 0) {
                fileListBox.appendChild(el('span', { className: 'form-hint' }, 'No CSV files selected yet.'));
                return;
            }
            fileListBox.appendChild(
                el('div', { className: 'chip-list' }, state.selectedFiles.map((f, idx) =>
                    el('span', { className: 'chip chip-active' }, [
                        el('span', {}, `${f.name} (${Math.max(1, Math.round(f.size / 1024))} KB)`),
                        el('button', {
                            type: 'button',
                            className: 'btn btn-ghost btn-xs',
                            'aria-label': `Remove ${f.name}`,
                            onClick: (e) => {
                                e.stopPropagation();
                                state.selectedFiles.splice(idx, 1);
                                refreshFileList();
                            }
                        }, '×')
                    ])
                ))
            );
        }

        function addFiles(fileList) {
            const incoming = Array.from(fileList || []).filter((f) =>
                f.name.toLowerCase().endsWith('.csv') || f.type === 'text/csv' || f.type === ''
            );
            for (const f of incoming) {
                if (!state.selectedFiles.some((existing) => existing.name === f.name && existing.size === f.size)) {
                    state.selectedFiles.push(f);
                }
            }
            refreshFileList();
        }

        fileInput.addEventListener('change', () => {
            addFiles(fileInput.files);
            fileInput.value = '';
        });

        const dropzone = el('div', {
            className: 'dropzone',
            tabindex: '0',
            role: 'button',
            onClick: () => fileInput.click(),
            onKeydown: (e) => {
                if (e.key === 'Enter' || e.key === ' ') {
                    e.preventDefault();
                    fileInput.click();
                }
            },
            onDragover: (e) => {
                e.preventDefault();
                dropzone.classList.add('dropzone-active');
            },
            onDragleave: () => {
                dropzone.classList.remove('dropzone-active');
            },
            onDrop: (e) => {
                e.preventDefault();
                dropzone.classList.remove('dropzone-active');
                addFiles(e.dataTransfer?.files);
            }
        }, [
            fileInput,
            el('div', { style: { fontWeight: '600', marginBottom: '0.25rem' } }, 'Drop one or more CSV statements here, or click to browse'),
            el('div', { className: 'form-hint' }, 'Supports Chase, Amex, and Citibank CSV exports. All parsing happens locally.')
        ]);

        refreshFileList();

        const stageBtn = el('button', { type: 'submit', className: 'btn btn-primary' }, 'Stage CSVs for Review →');

        return el('form', {
            className: 'card',
            onSubmit: async (e) => {
                e.preventDefault();
                const accountLabel = accountLabelInput.value.trim();
                const institution = institutionSelect.value;
                const defaultPayerIdVal = Number(payerSelect.value);

                if (!accountLabel) {
                    showToast('Account Label is required.', 'warning');
                    return;
                }
                if (!defaultPayerIdVal) {
                    showToast('Please select a Default Payer.', 'warning');
                    return;
                }
                if (state.selectedFiles.length === 0) {
                    showToast('Please select at least one CSV file.', 'warning');
                    return;
                }

                const formData = new FormData();
                formData.append('institution', institution);
                formData.append('accountLabel', accountLabel);
                formData.append('defaultPayerAttendeeId', String(defaultPayerIdVal));
                for (const file of state.selectedFiles) {
                    formData.append('files', file, file.name);
                }

                stageBtn.disabled = true;
                stageBtn.textContent = 'Parsing & Staging…';
                try {
                    const session = await api.stageEventCsv(eventId, formData);
                    hydrateSession(session);
                    showToast(`Staged ${session.candidates.length} rows from ${session.fileNames.length} file(s).`, 'success');
                    renderViewBody();
                } catch (err) {
                    showToast(err?.message || 'Failed to stage CSV files.', 'error');
                } finally {
                    stageBtn.disabled = false;
                    stageBtn.textContent = 'Stage CSVs for Review →';
                }
            }
        }, [
            el('div', { className: 'card-header' }, [
                el('h2', { className: 'card-title' }, 'Step 1: Select Card Account & Upload CSVs'),
                el('span', { className: 'badge badge-admin' }, 'Admin Only')
            ]),
            el('div', { className: 'form-row' }, [
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'csv-preset-select' }, 'Saved Account Preset'),
                    presetSelect
                ]),
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'csv-institution-select' }, 'Institution'),
                    institutionSelect
                ])
            ]),
            el('div', { className: 'form-row' }, [
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'csv-account-label' }, 'Account Label'),
                    accountLabelInput
                ]),
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'csv-default-payer' }, 'Default Payer'),
                    payerSelect
                ])
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label' }, 'CSV Statement Files'),
                dropzone,
                fileListBox
            ]),
            el('div', { style: { display: 'flex', justifyContent: 'flex-end', marginTop: '0.5rem' } }, [
                stageBtn
            ])
        ]);
    }

    function removeRow(row) {
        if (!row.kept) {
            return;
        }
        row.kept = false;
        state.undoStack.push([row.candidateId]);
        renderViewBody();
    }

    function removeAllOutsideDates() {
        const targets = state.rows.filter((r) => r.kept && r.isOutsideEventDates);
        if (targets.length === 0) {
            showToast('No kept rows are outside the event dates (±2d).', 'info');
            return;
        }
        for (const r of targets) {
            r.kept = false;
        }
        state.undoStack.push(targets.map((r) => r.candidateId));
        showToast(`Removed ${targets.length} row(s) outside event dates.`, 'info');
        renderViewBody();
    }

    function undoLastRemove() {
        const ids = state.undoStack.pop();
        if (!ids || ids.length === 0) {
            return;
        }
        for (const id of ids) {
            const row = state.rows.find((r) => r.candidateId === id);
            if (row) {
                row.kept = true;
                row.tombstoneGlobally = false;
            }
        }
        renderViewBody();
    }

    function matchesFilters(row) {
        if (state.filterEventDatesOnly && row.isOutsideEventDates) {
            return false;
        }
        const q = state.searchText.trim().toLowerCase();
        if (q) {
            const haystack = `${row.title} ${row.rawDescription} ${row.category} ${row.transactionDate}`.toLowerCase();
            if (!haystack.includes(q)) {
                return false;
            }
        }
        const absMajor = Math.abs(fromMinorUnits(row.signedOriginalAmountMinor, row.currencyCode, appState.currencies));
        if (state.minAmount !== '' && Number.isFinite(Number(state.minAmount))) {
            if (absMajor < Number(state.minAmount)) {
                return false;
            }
        }
        if (state.maxAmount !== '' && Number.isFinite(Number(state.maxAmount))) {
            if (absMajor > Number(state.maxAmount)) {
                return false;
            }
        }
        return true;
    }

    function buildStatusPills(row) {
        const pills = [];
        if (row.isAlreadyImportedInCurrentEvent) {
            pills.push(el('span', { className: 'badge badge-neutral' }, 'Already Imported'));
        } else if (row.alreadyImportedOtherEventName) {
            pills.push(el('span', { className: 'badge badge-warning' }, `In Other Event: ${row.alreadyImportedOtherEventName}`));
        } else if (row.isTombstoned) {
            pills.push(el('span', { className: 'badge badge-danger' }, 'Always Ignored'));
        } else if (row.isPotentialCollision) {
            pills.push(el('span', { className: 'badge badge-danger' }, 'Collision'));
        } else if (row.classification === 'Refund') {
            pills.push(el('span', { className: 'badge badge-info' }, 'Refund'));
        } else if (row.classification === 'CreditCardPayoff') {
            pills.push(el('span', { className: 'badge badge-neutral' }, 'CC Payoff'));
        } else {
            pills.push(el('span', { className: 'badge badge-success' }, 'New'));
        }

        if (row.isOutsideEventDates) {
            pills.push(el('span', { className: 'badge badge-warning' }, 'Outside ±2d'));
        }
        return el('div', { style: { display: 'flex', flexWrap: 'wrap', gap: '0.25rem' } }, pills);
    }

    function renderStep2Staging() {
        const session = state.session;
        const keptRows = state.rows.filter((r) => r.kept);
        const removedRows = state.rows.filter((r) => !r.kept);
        const outsideCount = keptRows.filter((r) => r.isOutsideEventDates).length;
        const visibleKeptRows = keptRows.filter(matchesFilters);

        const currencyList = Array.isArray(appState.currencies) && appState.currencies.length > 0
            ? appState.currencies
            : [{ code: 'USD' }, { code: 'EUR' }, { code: 'GBP' }, { code: 'JPY' }, { code: 'CAD' }, { code: 'MXN' }];

        const commitBtn = el('button', {
            type: 'button',
            className: 'btn btn-primary',
            disabled: state.committing || (keptRows.length === 0 && !removedRows.some((r) => r.tombstoneGlobally)),
            onClick: async () => {
                if (state.committing) {
                    return;
                }
                for (const r of keptRows) {
                    if (!r.title.trim()) {
                        showToast(`Please enter a title for transaction on ${r.transactionDate}.`, 'warning');
                        return;
                    }
                    if (!r.participantIds || r.participantIds.length === 0) {
                        showToast(`Please select at least one participant for "${r.title}".`, 'warning');
                        return;
                    }
                }

                state.committing = true;
                commitBtn.disabled = true;
                commitBtn.textContent = 'Committing…';

                const items = state.rows.map((r) => {
                    if (!r.kept) {
                        return {
                            candidateId: r.candidateId,
                            keep: false,
                            tombstoneGlobally: Boolean(r.tombstoneGlobally)
                        };
                    }
                    const rateNum = r.currencyCode === 'USD'
                        ? 1.0
                        : (r.exchangeRateToUsd !== null && r.exchangeRateToUsd !== '' && Number(r.exchangeRateToUsd) > 0
                            ? Number(r.exchangeRateToUsd)
                            : null);

                    return {
                        candidateId: r.candidateId,
                        keep: true,
                        tombstoneGlobally: false,
                        title: r.title.trim(),
                        category: r.category.trim() || 'General',
                        notes: null,
                        payerAttendeeId: Number(r.payerAttendeeId),
                        splitMode: 'Equal',
                        originalCurrencyCode: r.currencyCode,
                        exchangeRateToUsd: rateNum,
                        splits: r.participantIds.map((id) => ({ attendeeId: id, value: null }))
                    };
                });

                try {
                    const res = await api.commitStagingSession(eventId, session.stagingSessionId, { items });
                    try {
                        sessionStorage.removeItem(getStorageKey(eventId));
                    } catch {
                        // Ignore
                    }
                    showToast(
                        `Imported ${res.importedCount} expense(s), skipped ${res.skippedCount}, ignored ${res.tombstonedCount}.`,
                        'success'
                    );
                    navigate(`#/events/${eventId}`);
                } catch (err) {
                    showToast(err?.message || 'Commit failed.', 'error');
                    state.committing = false;
                    commitBtn.disabled = false;
                    commitBtn.textContent = `Commit Kept Expenses (${keptRows.length})`;
                }
            }
        }, `Commit Kept Expenses (${keptRows.length})`);

        const headerBanner = el('div', { className: 'card', style: { marginBottom: '1rem' } }, [
            el('div', { className: 'card-header' }, [
                el('div', {}, [
                    el('h2', { className: 'card-title' }, `Step 2: Staging Review — ${session.accountLabel} (${session.institution})`),
                    el('p', { className: 'page-subtitle' },
                        `Files: ${(session.fileNames || []).join(', ')} • Kept: ${keptRows.length} • Removed: ${removedRows.length} • Outside ±2d: ${outsideCount}`)
                ]),
                el('div', { className: 'page-actions' }, [
                    el('button', {
                        type: 'button',
                        className: 'btn btn-secondary btn-sm',
                        onClick: () => {
                            state.session = null;
                            state.rows = [];
                            try {
                                sessionStorage.removeItem(getStorageKey(eventId));
                            } catch {
                                // Ignore
                            }
                            renderViewBody();
                        }
                    }, 'Start Over'),
                    commitBtn
                ])
            ]),
            el('div', { className: 'toolbar', style: { marginBottom: 0 } }, [
                el('div', { className: 'toolbar-group' }, [
                    el('label', { className: 'toggle-switch' }, [
                        el('input', {
                            type: 'checkbox',
                            checked: state.filterEventDatesOnly,
                            onChange: (e) => {
                                state.filterEventDatesOnly = Boolean(e.target.checked);
                                renderViewBody();
                            }
                        }),
                        el('span', {}, 'Filter to Event Dates (±2d)')
                    ]),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-secondary btn-xs',
                        disabled: outsideCount === 0,
                        onClick: removeAllOutsideDates
                    }, `Remove All Outside Event Dates (${outsideCount})`),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-secondary btn-xs',
                        disabled: state.undoStack.length === 0,
                        onClick: undoLastRemove
                    }, '↶ Undo Remove'),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-ghost btn-xs',
                        onClick: () => {
                            state.showRemovedDrawer = !state.showRemovedDrawer;
                            renderViewBody();
                        }
                    }, `${state.showRemovedDrawer ? 'Hide' : 'Show'} Removed (${removedRows.length})`)
                ]),
                el('div', { className: 'toolbar-group' }, [
                    el('input', {
                        type: 'search',
                        className: 'form-control',
                        style: { width: '200px' },
                        placeholder: 'Search merchant/category…',
                        value: state.searchText,
                        onInput: (e) => {
                            state.searchText = e.target.value;
                            renderTableOnly();
                        }
                    }),
                    el('input', {
                        type: 'number',
                        step: 'any',
                        min: '0',
                        className: 'form-control',
                        style: { width: '95px' },
                        placeholder: 'Min $',
                        value: state.minAmount,
                        onInput: (e) => {
                            state.minAmount = e.target.value;
                            renderTableOnly();
                        }
                    }),
                    el('input', {
                        type: 'number',
                        step: 'any',
                        min: '0',
                        className: 'form-control',
                        style: { width: '95px' },
                        placeholder: 'Max $',
                        value: state.maxAmount,
                        onInput: (e) => {
                            state.maxAmount = e.target.value;
                            renderTableOnly();
                        }
                    })
                ])
            ])
        ]);

        const tableContainer = el('div');

        function renderTableOnly() {
            clearEl(tableContainer);
            const filtered = keptRows.filter(matchesFilters);

            if (filtered.length === 0) {
                tableContainer.appendChild(
                    el('div', { className: 'card empty-state' }, [
                        el('p', { className: 'page-subtitle' },
                            keptRows.length === 0
                                ? 'All staged rows have been removed. Open the Removed drawer to restore rows or start over.'
                                : 'No kept rows match the current date/search/amount filter.')
                    ])
                );
                return;
            }

            tableContainer.appendChild(
                el('div', { className: 'table-wrap' }, [
                    el('table', { className: 'data-table staging-table' }, [
                        el('thead', {}, el('tr', {}, [
                            el('th', {}, 'Date'),
                            el('th', {}, 'Title & Raw Description'),
                            el('th', {}, 'Status'),
                            el('th', {}, 'Payer'),
                            el('th', {}, 'Participants'),
                            el('th', {}, 'Amount / Currency & Rate'),
                            el('th', {}, '')
                        ])),
                        el('tbody', {}, filtered.map((row) => {
                            let rowClass = '';
                            if (row.isPotentialCollision) {
                                rowClass = 'row-collision';
                            } else if (row.isOutsideEventDates) {
                                rowClass = 'row-outside-dates';
                            } else if (row.isAlreadyImportedInCurrentEvent || row.isTombstoned) {
                                rowClass = 'row-imported';
                            }

                            const usdPreviewEl = el('div', { className: 'form-hint' });
                            function updateUsdPreview() {
                                const usd = computeRowUsdCents(row);
                                usdPreviewEl.textContent = usd === null
                                    ? `USD: Pending (${row.rateSource})`
                                    : `USD: ${formatUsdCents(usd)} (${row.rateSource})`;
                            }
                            updateUsdPreview();

                            const rateInput = el('input', {
                                type: 'number',
                                step: 'any',
                                min: '0.000001',
                                className: 'form-control',
                                style: { width: '88px', padding: '0.28rem 0.45rem', fontSize: '0.82rem' },
                                placeholder: 'Rate',
                                value: row.currencyCode === 'USD' ? '1' : (row.exchangeRateToUsd ?? ''),
                                disabled: row.currencyCode === 'USD',
                                onInput: (e) => {
                                    row.exchangeRateToUsd = e.target.value;
                                    row.rateSource = e.target.value ? 'Manual' : 'Pending';
                                    updateUsdPreview();
                                }
                            });

                            const currencySelect = el('select', {
                                className: 'form-select',
                                style: { width: '82px', padding: '0.28rem 0.4rem', fontSize: '0.82rem' },
                                onChange: (e) => {
                                    row.currencyCode = e.target.value;
                                    if (row.currencyCode === 'USD') {
                                        row.exchangeRateToUsd = 1.0;
                                        row.rateSource = 'BaseUsd';
                                        rateInput.value = '1';
                                        rateInput.disabled = true;
                                    } else {
                                        rateInput.disabled = false;
                                        if (row.rateSource === 'BaseUsd') {
                                            row.exchangeRateToUsd = '';
                                            row.rateSource = 'Pending';
                                            rateInput.value = '';
                                        }
                                    }
                                    updateUsdPreview();
                                }
                            }, currencyList.map((c) =>
                                el('option', { value: c.code, selected: c.code === row.currencyCode }, c.code)
                            ));

                            return el('tr', { className: rowClass }, [
                                el('td', { style: { whiteSpace: 'nowrap', fontSize: '0.84rem' } }, row.transactionDate),
                                el('td', { style: { minWidth: '220px' } }, [
                                    el('input', {
                                        type: 'text',
                                        className: 'form-control',
                                        style: { padding: '0.3rem 0.5rem', fontSize: '0.86rem', marginBottom: '0.25rem' },
                                        value: row.title,
                                        onInput: (e) => {
                                            row.title = e.target.value;
                                        }
                                    }),
                                    el('div', {
                                        className: 'form-hint',
                                        style: { fontFamily: 'var(--font-mono)', fontSize: '0.72rem', wordBreak: 'break-word' }
                                    }, `${row.rawDescription} • ${row.category}`)
                                ]),
                                el('td', {}, buildStatusPills(row)),
                                el('td', {}, [
                                    el('select', {
                                        className: 'form-select',
                                        style: { minWidth: '125px', padding: '0.28rem 0.45rem', fontSize: '0.82rem' },
                                        onChange: (e) => {
                                            row.payerAttendeeId = Number(e.target.value);
                                        }
                                    }, allAttendees.map((a) =>
                                        el('option', {
                                            value: String(a.attendeeId),
                                            selected: Number(row.payerAttendeeId) === a.attendeeId
                                        }, a.nickname || a.fullName)
                                    ))
                                ]),
                                el('td', { style: { minWidth: '180px' } }, [
                                    el('div', { className: 'chip-list' }, participantPool.map((a) => {
                                        const active = row.participantIds.includes(a.attendeeId);
                                        const chip = el('button', {
                                            type: 'button',
                                            className: active ? 'chip chip-active' : 'chip',
                                            style: { padding: '0.16rem 0.48rem', fontSize: '0.76rem' },
                                            onClick: () => {
                                                const idx = row.participantIds.indexOf(a.attendeeId);
                                                if (idx >= 0) {
                                                    row.participantIds.splice(idx, 1);
                                                    chip.className = 'chip';
                                                } else {
                                                    row.participantIds.push(a.attendeeId);
                                                    chip.className = 'chip chip-active';
                                                }
                                            }
                                        }, a.nickname || a.fullName);
                                        return chip;
                                    }))
                                ]),
                                el('td', { style: { minWidth: '175px' } }, [
                                    el('div', { className: 'amount-cell', style: { marginBottom: '0.25rem' } },
                                        formatMinor(row.signedOriginalAmountMinor, row.currencyCode, appState.currencies)
                                    ),
                                    el('div', { style: { display: 'flex', gap: '0.3rem', alignItems: 'center' } }, [
                                        currencySelect,
                                        rateInput
                                    ]),
                                    usdPreviewEl
                                ]),
                                el('td', { style: { whiteSpace: 'nowrap' } }, [
                                    el('button', {
                                        type: 'button',
                                        className: 'btn btn-danger btn-xs',
                                        title: 'Remove row from import',
                                        onClick: () => removeRow(row)
                                    }, '× Remove')
                                ])
                            ]);
                        }))
                    ])
                ])
            );
        }

        renderTableOnly();

        const parts = [headerBanner];

        if (state.showRemovedDrawer) {
            parts.push(
                el('div', { className: 'card', style: { marginBottom: '1rem' } }, [
                    el('div', { className: 'card-header' }, [
                        el('h3', { className: 'card-title' }, `Removed / Excluded Rows (${removedRows.length})`),
                        el('span', { className: 'form-hint' }, 'Check "Always Ignore" to permanently skip a transaction in future imports across all events.')
                    ]),
                    removedRows.length === 0
                        ? el('p', { className: 'page-subtitle' }, 'No removed rows.')
                        : el('div', { className: 'table-wrap' }, [
                            el('table', { className: 'data-table' }, [
                                el('thead', {}, el('tr', {}, [
                                    el('th', {}, 'Date'),
                                    el('th', {}, 'Description'),
                                    el('th', {}, 'Amount'),
                                    el('th', {}, 'Always Ignore'),
                                    el('th', {}, 'Action')
                                ])),
                                el('tbody', {}, removedRows.map((row) =>
                                    el('tr', { className: 'row-excluded' }, [
                                        el('td', { style: { whiteSpace: 'nowrap' } }, row.transactionDate),
                                        el('td', {}, [
                                            el('div', { style: { fontWeight: '600' } }, row.title),
                                            el('div', { className: 'form-hint', style: { fontFamily: 'var(--font-mono)', fontSize: '0.72rem' } }, row.rawDescription)
                                        ]),
                                        el('td', { className: 'amount-cell' },
                                            formatMinor(row.signedOriginalAmountMinor, row.currencyCode, appState.currencies)
                                        ),
                                        el('td', {}, [
                                            el('label', { className: 'form-check' }, [
                                                el('input', {
                                                    type: 'checkbox',
                                                    checked: row.tombstoneGlobally,
                                                    onChange: (e) => {
                                                        row.tombstoneGlobally = Boolean(e.target.checked);
                                                    }
                                                }),
                                                el('span', { className: 'form-hint' }, 'Always Ignore')
                                            ])
                                        ]),
                                        el('td', {}, [
                                            el('button', {
                                                type: 'button',
                                                className: 'btn btn-secondary btn-xs',
                                                onClick: () => {
                                                    row.kept = true;
                                                    row.tombstoneGlobally = false;
                                                    renderViewBody();
                                                }
                                            }, 'Restore')
                                        ])
                                    ])
                                ))
                            ])
                        ])
                ])
            );
        }

        parts.push(tableContainer);
        return el('div', {}, parts);
    }

    function renderViewBody() {
        clearEl(contentSlot);
        if (!state.session) {
            contentSlot.appendChild(renderStep1Upload());
        } else {
            contentSlot.appendChild(renderStep2Staging());
        }
    }

    renderViewBody();

    clearEl(container);
    container.appendChild(
        el('div', {}, [
            el('div', { className: 'page-header' }, [
                el('div', {}, [
                    el('h1', { className: 'page-title' }, `Import CSV — ${eventDetail.name}`),
                    el('p', { className: 'page-subtitle' },
                        `${formatDateRange(eventDetail.startDate, eventDetail.endDate)} • Default Currency: ${eventDetail.defaultCurrencyCode}`)
                ]),
                el('div', { className: 'page-actions' }, [
                    el('a', { href: `#/events/${eventId}`, className: 'btn btn-secondary btn-sm' }, '← Back to Event')
                ])
            ]),
            contentSlot
        ])
    );
}
