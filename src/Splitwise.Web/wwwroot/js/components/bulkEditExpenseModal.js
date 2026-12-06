import { api } from '../api.js';
import { el, clearEl } from '../formatters.js';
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

const SPLIT_ACTIONS = [
    { id: 'Replace', label: 'Replace Splits' },
    { id: 'AddAttendees', label: 'Add Attendees' },
    { id: 'RemoveAttendees', label: 'Remove Attendees' }
];

const REPLACE_SPLIT_MODES = [
    { id: 'Equal', label: 'Equal' },
    { id: 'Percent', label: 'Percent' },
    { id: 'Shares', label: 'Shares' }
];

const NOTES_MODES = [
    { id: 'Replace', label: 'Replace' },
    { id: 'Append', label: 'Append' },
    { id: 'Clear', label: 'Clear' }
];

function todayIsoDate() {
    return new Date().toISOString().slice(0, 10);
}

function createOptInSection({ id, title, initialChecked = false, onToggle, bodyChildren }) {
    const checkbox = el('input', {
        type: 'checkbox',
        id,
        checked: initialChecked
    });

    const bodyContainer = el('div', {
        style: {
            marginTop: '0.6rem',
            display: initialChecked ? 'block' : 'none'
        }
    }, bodyChildren);

    checkbox.addEventListener('change', () => {
        bodyContainer.style.display = checkbox.checked ? 'block' : 'none';
        if (typeof onToggle === 'function') {
            onToggle(checkbox.checked);
        }
    });

    const headerLabel = el('label', {
        className: 'form-check',
        for: id,
        style: { fontWeight: '600', cursor: 'pointer', margin: '0' }
    }, [
        checkbox,
        el('span', {}, title)
    ]);

    const sectionEl = el('div', {
        className: 'bulk-section card',
        style: {
            padding: '0.75rem 0.9rem',
            marginBottom: '0.65rem'
        }
    }, [
        headerLabel,
        bodyContainer
    ]);

    return {
        sectionEl,
        checkbox,
        isChecked: () => checkbox.checked
    };
}

export function openBulkEditExpenseModal({ event, selectedExpenses, onSaved }) {
    if (!Array.isArray(selectedExpenses) || selectedExpenses.length === 0) {
        showToast('Select at least one expense to edit.', 'warning');
        return;
    }

    const attendees = Array.isArray(event?.attendees) ? event.attendees : [];
    if (attendees.length === 0) {
        showToast('No attendees found for this event.', 'warning');
        return;
    }

    const defaultParticipantIds = () => {
        const defs = attendees.filter((a) => a.isDefaultParticipant).map((a) => a.attendeeId);
        return defs.length > 0 ? defs : attendees.map((a) => a.attendeeId);
    };

    // Mutable modal state
    let splitAction = 'Replace';
    let replaceSplitMode = 'Equal';
    const selectedIds = new Set(defaultParticipantIds());
    const inputMap = new Map();
    let currentExpenseType = 'Expense';
    let currentNotesMode = 'Replace';
    let isSubmitting = false;

    const errorBanner = el('div', { className: 'banner banner-danger hidden' });
    const validationBanner = el('div', { className: 'banner banner-warning', style: { marginTop: '0.5rem' } });

    const submitBtn = el('button', {
        type: 'submit',
        className: 'btn btn-primary',
        disabled: true
    }, `Apply to ${selectedExpenses.length} Expense(s)`);

    const cancelBtn = el('button', {
        type: 'button',
        className: 'btn btn-secondary',
        onClick: () => closeModal()
    }, 'Cancel');

    // 1. Payer controls
    const payerSelect = el('select', { className: 'form-select', id: 'bulk-exp-payer' },
        attendees.map((a) =>
            el('option', { value: String(a.attendeeId) }, a.fullName)
        )
    );

    // 2. Participants / Splits controls
    const splitActionTabsContainer = el('div', { className: 'tabs', style: { marginBottom: '0.6rem' } });
    const splitChipsContainer = el('div', { className: 'chip-list' });
    const replaceModeTabsContainer = el('div', { className: 'tabs', style: { marginTop: '0.6rem', marginBottom: '0.6rem' } });
    const splitInputsContainer = el('div', {});
    const splitHintEl = el('div', { className: 'form-hint', style: { marginTop: '0.4rem' } });

    // 3. Category controls
    const categoryDatalist = el('datalist', { id: 'bulk-exp-category-list' },
        COMMON_CATEGORIES.map((cat) => el('option', { value: cat }))
    );
    const categoryInput = el('input', {
        type: 'text',
        className: 'form-control',
        id: 'bulk-exp-category',
        list: 'bulk-exp-category-list',
        value: 'General',
        placeholder: 'General'
    });

    // 4. Date controls
    const dateInput = el('input', {
        type: 'date',
        className: 'form-control',
        id: 'bulk-exp-date',
        value: todayIsoDate()
    });

    // 5. Expense Type toggle controls
    const typeExpenseBtn = el('button', {
        type: 'button',
        className: 'btn btn-sm btn-primary'
    }, 'Expense');
    const typeRefundBtn = el('button', {
        type: 'button',
        className: 'btn btn-sm btn-secondary'
    }, 'Refund / Credit');

    function updateTypeButtons() {
        typeExpenseBtn.className = `btn btn-sm ${currentExpenseType === 'Expense' ? 'btn-primary' : 'btn-secondary'}`;
        typeRefundBtn.className = `btn btn-sm ${currentExpenseType === 'Refund' ? 'btn-danger' : 'btn-secondary'}`;
    }

    typeExpenseBtn.addEventListener('click', () => {
        currentExpenseType = 'Expense';
        updateTypeButtons();
        validateAndSyncUi();
    });
    typeRefundBtn.addEventListener('click', () => {
        currentExpenseType = 'Refund';
        updateTypeButtons();
        validateAndSyncUi();
    });

    // 6. Notes controls
    const notesModeSelect = el('select', { className: 'form-select', id: 'bulk-exp-notes-mode' },
        NOTES_MODES.map((m) => el('option', { value: m.id }, m.label))
    );
    const notesInput = el('textarea', {
        className: 'form-control',
        id: 'bulk-exp-notes',
        rows: '2',
        placeholder: 'Enter notes…'
    });

    notesModeSelect.addEventListener('change', () => {
        currentNotesMode = notesModeSelect.value;
        const isClear = currentNotesMode === 'Clear';
        notesInput.disabled = isClear;
        notesInput.style.display = isClear ? 'none' : 'block';
        validateAndSyncUi();
    });

    function ensureDefaultValuesForMode(mode) {
        const selected = attendees.filter((a) => selectedIds.has(a.attendeeId));
        if (selected.length === 0) {
            return;
        }
        if (mode === 'Percent') {
            const allPresent = selected.every((a) => inputMap.has(a.attendeeId));
            if (!allPresent) {
                const base = Math.floor(10000 / selected.length);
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
        }
    }

    function renderSplitActionTabs() {
        clearEl(splitActionTabsContainer);
        for (const act of SPLIT_ACTIONS) {
            const btn = el('button', {
                type: 'button',
                className: splitAction === act.id ? 'tab-btn active' : 'tab-btn',
                onClick: () => {
                    splitAction = act.id;
                    renderSplitActionTabs();
                    renderReplaceSection();
                    validateAndSyncUi();
                }
            }, act.label);
            splitActionTabsContainer.appendChild(btn);
        }
    }

    function renderChips() {
        clearEl(splitChipsContainer);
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
                    renderReplaceSection();
                    validateAndSyncUi();
                }
            }, [
                el('span', {
                    className: 'avatar avatar-sm',
                    style: { backgroundColor: att.avatarColor || '#2563EB' }
                }, att.fullName.slice(0, 1).toUpperCase()),
                el('span', {}, att.fullName)
            ]);
            splitChipsContainer.appendChild(chip);
        }
    }

    function renderReplaceModeTabs() {
        clearEl(replaceModeTabsContainer);
        for (const mode of REPLACE_SPLIT_MODES) {
            const btn = el('button', {
                type: 'button',
                className: replaceSplitMode === mode.id ? 'tab-btn active' : 'tab-btn',
                onClick: () => {
                    replaceSplitMode = mode.id;
                    inputMap.clear();
                    ensureDefaultValuesForMode(mode.id);
                    renderReplaceModeTabs();
                    renderReplaceInputs();
                    validateAndSyncUi();
                }
            }, mode.label);
            replaceModeTabsContainer.appendChild(btn);
        }
    }

    function renderReplaceInputs() {
        clearEl(splitInputsContainer);
        if (splitAction !== 'Replace') {
            return;
        }

        const selected = attendees.filter((a) => selectedIds.has(a.attendeeId));
        if (replaceSplitMode === 'Equal' || selected.length === 0) {
            return;
        }

        ensureDefaultValuesForMode(replaceSplitMode);
        const rowsEl = el('div', {
            style: { display: 'flex', flexDirection: 'column', gap: '0.45rem', marginBottom: '0.5rem' }
        });

        for (const att of selected) {
            const val = inputMap.get(att.attendeeId);
            const inputEl = el('input', {
                type: 'number',
                className: 'form-control',
                style: { width: '130px' },
                min: replaceSplitMode === 'Shares' ? '0.01' : '0',
                step: replaceSplitMode === 'Percent' ? '0.01' : '0.5',
                value: val !== undefined && val !== null ? String(val) : (replaceSplitMode === 'Shares' ? '1' : '0'),
                onInput: (e) => {
                    inputMap.set(att.attendeeId, Number(e.target.value));
                    validateAndSyncUi();
                }
            });

            const suffix = replaceSplitMode === 'Percent' ? '%' : 'shares';
            rowsEl.appendChild(
                el('div', {
                    style: { display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '0.5rem' }
                }, [
                    el('span', { style: { fontSize: '0.9rem' } }, att.fullName),
                    el('div', { style: { display: 'flex', alignItems: 'center', gap: '0.35rem' } }, [
                        inputEl,
                        el('span', { className: 'form-hint', style: { margin: '0', minWidth: '42px' } }, suffix)
                    ])
                ])
            );
        }

        splitInputsContainer.appendChild(rowsEl);
    }

    function renderReplaceSection() {
        if (splitAction === 'Replace') {
            replaceModeTabsContainer.style.display = 'flex';
            renderReplaceModeTabs();
            renderReplaceInputs();
            splitHintEl.textContent = 'Replaces participant splits across all selected expenses (Exact mode is not available in bulk edit).';
        } else if (splitAction === 'AddAttendees') {
            replaceModeTabsContainer.style.display = 'none';
            clearEl(splitInputsContainer);
            splitHintEl.textContent = 'Adds selected attendees to each expense and recalculates shares cleanly.';
        } else {
            replaceModeTabsContainer.style.display = 'none';
            clearEl(splitInputsContainer);
            splitHintEl.textContent = 'Removes selected attendees from each expense. Fails atomically if any expense would have 0 participants.';
        }
    }

    // Build opt-in sections
    const payerSection = createOptInSection({
        id: 'bulk-opt-payer',
        title: 'Change Payer',
        onToggle: () => validateAndSyncUi(),
        bodyChildren: [
            el('label', { className: 'form-label', for: 'bulk-exp-payer' }, 'Paid By'),
            payerSelect
        ]
    });

    const splitSection = createOptInSection({
        id: 'bulk-opt-splits',
        title: 'Change Participants / Splits',
        onToggle: () => validateAndSyncUi(),
        bodyChildren: [
            splitActionTabsContainer,
            el('div', { className: 'toolbar', style: { marginBottom: '0.4rem' } }, [
                el('label', { className: 'form-label', style: { margin: '0' } }, 'Attendees'),
                el('div', { className: 'toolbar-group' }, [
                    el('button', {
                        type: 'button',
                        className: 'btn btn-xs btn-secondary',
                        onClick: () => {
                            selectedIds.clear();
                            defaultParticipantIds().forEach((id) => selectedIds.add(id));
                            inputMap.clear();
                            renderChips();
                            renderReplaceSection();
                            validateAndSyncUi();
                        }
                    }, 'Defaults'),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-xs btn-secondary',
                        onClick: () => {
                            attendees.forEach((a) => selectedIds.add(a.attendeeId));
                            inputMap.clear();
                            renderChips();
                            renderReplaceSection();
                            validateAndSyncUi();
                        }
                    }, 'All'),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-xs btn-ghost',
                        onClick: () => {
                            selectedIds.clear();
                            inputMap.clear();
                            renderChips();
                            renderReplaceSection();
                            validateAndSyncUi();
                        }
                    }, 'Clear')
                ])
            ]),
            splitChipsContainer,
            replaceModeTabsContainer,
            splitInputsContainer,
            splitHintEl
        ]
    });

    const categorySection = createOptInSection({
        id: 'bulk-opt-category',
        title: 'Change Category',
        onToggle: () => validateAndSyncUi(),
        bodyChildren: [
            el('label', { className: 'form-label', for: 'bulk-exp-category' }, 'Category'),
            categoryInput,
            categoryDatalist
        ]
    });

    const dateSection = createOptInSection({
        id: 'bulk-opt-date',
        title: 'Change Date',
        onToggle: () => validateAndSyncUi(),
        bodyChildren: [
            el('label', { className: 'form-label', for: 'bulk-exp-date' }, 'Expense Date'),
            dateInput
        ]
    });

    const typeSection = createOptInSection({
        id: 'bulk-opt-type',
        title: 'Change Type (Expense / Refund)',
        onToggle: () => validateAndSyncUi(),
        bodyChildren: [
            el('div', { className: 'toolbar-group' }, [typeExpenseBtn, typeRefundBtn]),
            el('div', { className: 'form-hint', style: { marginTop: '0.35rem' } }, 'Flips amounts and split shares if changing between Expense and Refund.')
        ]
    });

    const notesSection = createOptInSection({
        id: 'bulk-opt-notes',
        title: 'Update Notes',
        onToggle: () => validateAndSyncUi(),
        bodyChildren: [
            el('div', { className: 'form-group', style: { marginBottom: '0.5rem' } }, [
                el('label', { className: 'form-label', for: 'bulk-exp-notes-mode' }, 'Notes Action'),
                notesModeSelect
            ]),
            notesInput
        ]
    });

    function validateForm() {
        const anyChecked =
            payerSection.isChecked() ||
            splitSection.isChecked() ||
            categorySection.isChecked() ||
            dateSection.isChecked() ||
            typeSection.isChecked() ||
            notesSection.isChecked();

        if (!anyChecked) {
            return { valid: false, error: 'Select at least one field to update.' };
        }

        if (categorySection.isChecked() && !categoryInput.value.trim()) {
            return { valid: false, error: 'Category cannot be empty.' };
        }

        if (dateSection.isChecked() && !/^\d{4}-\d{2}-\d{2}$/.test(dateInput.value)) {
            return { valid: false, error: 'Please enter a valid expense date.' };
        }

        if (notesSection.isChecked() && currentNotesMode !== 'Clear' && !notesInput.value.trim()) {
            return { valid: false, error: `Enter notes text to ${currentNotesMode.toLowerCase()}, or choose Clear.` };
        }

        if (splitSection.isChecked()) {
            const selected = attendees.filter((a) => selectedIds.has(a.attendeeId));
            if (selected.length === 0) {
                return { valid: false, error: 'Select at least one attendee for the split update.' };
            }

            if (splitAction === 'Replace') {
                if (replaceSplitMode === 'Percent') {
                    const vals = selected.map((a) => Number(inputMap.get(a.attendeeId) ?? 0));
                    if (vals.some((v) => !Number.isFinite(v) || v < 0)) {
                        return { valid: false, error: 'Percentages must be non-negative numbers.' };
                    }
                    const sumPct = vals.reduce((acc, v) => acc + v, 0);
                    if (Math.abs(sumPct - 100) > 0.01) {
                        return { valid: false, error: `Percentages sum to ${sumPct.toFixed(2)}% (must equal 100%).` };
                    }
                } else if (replaceSplitMode === 'Shares') {
                    const vals = selected.map((a) => Number(inputMap.get(a.attendeeId) ?? 1));
                    if (vals.some((v) => !Number.isFinite(v) || v <= 0)) {
                        return { valid: false, error: 'All share weights must be greater than 0.' };
                    }
                }
            }
        }

        return { valid: true, error: null };
    }

    function validateAndSyncUi() {
        const result = validateForm();
        if (result.valid) {
            validationBanner.classList.add('hidden');
            validationBanner.textContent = '';
        } else {
            validationBanner.textContent = result.error;
            validationBanner.classList.remove('hidden');
        }
        submitBtn.disabled = isSubmitting || !result.valid;
        return result;
    }

    categoryInput.addEventListener('input', validateAndSyncUi);
    dateInput.addEventListener('input', validateAndSyncUi);
    notesInput.addEventListener('input', validateAndSyncUi);
    payerSelect.addEventListener('change', validateAndSyncUi);

    function buildPayload() {
        const selected = attendees
            .filter((a) => selectedIds.has(a.attendeeId))
            .sort((a, b) => a.attendeeId - b.attendeeId);

        let splitUpdate = null;
        if (splitSection.isChecked()) {
            if (splitAction === 'Replace') {
                splitUpdate = {
                    action: 'Replace',
                    splitMode: replaceSplitMode,
                    splits: selected.map((a) => ({
                        attendeeId: a.attendeeId,
                        value: replaceSplitMode === 'Equal' ? null : Number(inputMap.get(a.attendeeId) ?? (replaceSplitMode === 'Shares' ? 1 : 0))
                    })),
                    attendeeIds: null
                };
            } else {
                splitUpdate = {
                    action: splitAction,
                    splitMode: null,
                    splits: null,
                    attendeeIds: selected.map((a) => a.attendeeId)
                };
            }
        }

        return {
            expenseIds: selectedExpenses.map((e) => e.expenseId),
            payerAttendeeId: payerSection.isChecked() ? Number(payerSelect.value) : null,
            category: categorySection.isChecked() ? categoryInput.value.trim() : null,
            expenseDate: dateSection.isChecked() ? dateInput.value : null,
            expenseType: typeSection.isChecked() ? currentExpenseType : null,
            notesMode: notesSection.isChecked() ? currentNotesMode : null,
            notes: notesSection.isChecked() && currentNotesMode !== 'Clear' ? notesInput.value.trim() : null,
            splitUpdate
        };
    }

    const formEl = el('form', {
        onSubmit: async (e) => {
            e.preventDefault();
            errorBanner.classList.add('hidden');

            const check = validateAndSyncUi();
            if (!check.valid) {
                errorBanner.textContent = check.error;
                errorBanner.classList.remove('hidden');
                return;
            }

            isSubmitting = true;
            submitBtn.disabled = true;

            try {
                const payload = buildPayload();
                const result = await api.bulkUpdateExpenses(event.eventId, payload);
                const count = result?.updatedCount ?? selectedExpenses.length;
                showToast(`Updated ${count} expense(s).`, 'success');
                closeModal();
                if (typeof onSaved === 'function') {
                    await onSaved(result);
                }
            } catch (err) {
                errorBanner.textContent = err?.message || 'Failed to bulk update expenses.';
                errorBanner.classList.remove('hidden');
            } finally {
                isSubmitting = false;
                validateAndSyncUi();
            }
        }
    }, [
        el('div', { className: 'form-hint', style: { marginTop: '0', marginBottom: '0.75rem' } },
            `Editing ${selectedExpenses.length} selected expense(s). Only checked sections will be modified; unchecked fields remain unchanged.`
        ),
        errorBanner,
        payerSection.sectionEl,
        splitSection.sectionEl,
        categorySection.sectionEl,
        dateSection.sectionEl,
        typeSection.sectionEl,
        notesSection.sectionEl,
        validationBanner,
        el('div', { className: 'modal-footer', style: { margin: '0.75rem -1.2rem -1.15rem' } }, [
            cancelBtn,
            submitBtn
        ])
    ]);

    renderSplitActionTabs();
    renderChips();
    renderReplaceSection();
    validateAndSyncUi();

    openModal({
        title: `Bulk Edit ${selectedExpenses.length} Expense(s)`,
        body: formEl,
        wide: true
    });
}

export function openBulkDeleteExpensesModal({ event, selectedExpenses, isAdmin, onDeleted }) {
    if (!isAdmin) {
        showToast('Admin access is required for bulk delete.', 'error');
        return;
    }

    if (!Array.isArray(selectedExpenses) || selectedExpenses.length === 0) {
        showToast('Select at least one expense to delete.', 'warning');
        return;
    }

    const hasCsv = selectedExpenses.some((e) => e.sourceType === 'CsvImport');
    let scope = 'none';

    const errorBanner = el('div', { className: 'banner banner-danger hidden' });

    const scopeSelect = el('select', { className: 'form-select', id: 'bulk-del-tombstone-scope' }, [
        el('option', { value: 'none' }, 'Delete from this event only (can be re-imported later)'),
        el('option', { value: 'event' }, 'Delete & ignore in this event on future CSV uploads'),
        el('option', { value: 'global' }, 'Delete & ignore globally across ALL events')
    ]);
    scopeSelect.addEventListener('change', () => {
        scope = scopeSelect.value;
    });

    const cancelBtn = el('button', {
        type: 'button',
        className: 'btn btn-secondary',
        onClick: () => closeModal()
    }, 'Cancel');

    const confirmBtn = el('button', {
        type: 'button',
        className: 'btn btn-danger',
        onClick: async () => {
            errorBanner.classList.add('hidden');
            confirmBtn.disabled = true;
            try {
                const payload = {
                    expenseIds: selectedExpenses.map((e) => e.expenseId),
                    tombstoneScope: hasCsv ? scope : 'none'
                };
                const result = await api.bulkDeleteExpenses(event.eventId, payload);
                const count = result?.deletedCount ?? selectedExpenses.length;
                showToast(`Deleted ${count} expense(s).`, 'success');
                closeModal();
                if (typeof onDeleted === 'function') {
                    await onDeleted(result);
                }
            } catch (err) {
                errorBanner.textContent = err?.message || 'Failed to delete selected expenses.';
                errorBanner.classList.remove('hidden');
                confirmBtn.disabled = false;
            }
        }
    }, `Delete ${selectedExpenses.length} Expense(s)`);

    const bodyEl = el('div', {}, [
        errorBanner,
        el('p', { style: { marginTop: '0' } },
            `Are you sure you want to permanently delete ${selectedExpenses.length} selected expense(s)? This action cannot be undone.`
        ),
        hasCsv
            ? el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'bulk-del-tombstone-scope' }, 'Tombstone Scope (CSV Re-Import Behavior)'),
                scopeSelect
            ])
            : null,
        el('div', { className: 'modal-footer', style: { margin: '0.75rem -1.2rem -1.15rem' } }, [
            cancelBtn,
            confirmBtn
        ])
    ]);

    openModal({
        title: `Bulk Delete ${selectedExpenses.length} Expense(s)`,
        body: bodyEl
    });
}
