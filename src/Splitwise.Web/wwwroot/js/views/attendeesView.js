import { api } from '../api.js';
import { el, clearEl, getInitials } from '../formatters.js';
import { openModal, closeModal } from '../components/modal.js';
import { showToast } from '../components/toast.js';

const AVATAR_PALETTE = [
    '#2563EB',
    '#10B981',
    '#D97706',
    '#DC2626',
    '#7C3AED',
    '#0891B2',
    '#DB2777',
    '#4F46E5'
];

function openAttendeeModal({ attendee = null, isAdmin = false, onSaved }) {
    const isEdit = Boolean(attendee && attendee.attendeeId);

    const fullNameInput = el('input', {
        type: 'text',
        className: 'form-control',
        id: 'att-modal-name',
        required: true,
        maxLength: 80,
        placeholder: 'e.g., Alex Rivera',
        value: attendee?.fullName || ''
    });

    const nicknameInput = el('input', {
        type: 'text',
        className: 'form-control',
        id: 'att-modal-nick',
        maxLength: 50,
        placeholder: 'Optional short name',
        value: attendee?.nickname || ''
    });

    const handleInput = el('input', {
        type: 'text',
        className: 'form-control',
        id: 'att-modal-handle',
        maxLength: 80,
        placeholder: 'e.g., @alex-venmo or Zelle email',
        value: attendee?.paymentHandle || ''
    });

    let selectedColor = attendee?.avatarColor || AVATAR_PALETTE[0];
    const colorSwatches = el('div', { className: 'toolbar-group', style: { gap: '0.4rem' } });

    function renderSwatches() {
        clearEl(colorSwatches);
        for (const color of AVATAR_PALETTE) {
            const active = selectedColor.toUpperCase() === color.toUpperCase();
            colorSwatches.appendChild(
                el('button', {
                    type: 'button',
                    'aria-label': `Select color ${color}`,
                    style: {
                        width: '26px',
                        height: '26px',
                        borderRadius: '50%',
                        backgroundColor: color,
                        border: active ? '3px solid var(--text-primary)' : '2px solid transparent',
                        cursor: 'pointer'
                    },
                    onClick: () => {
                        selectedColor = color;
                        renderSwatches();
                    }
                })
            );
        }
    }
    renderSwatches();

    const notesInput = el('textarea', {
        className: 'form-control',
        id: 'att-modal-notes',
        rows: 2,
        maxLength: 300,
        placeholder: 'Optional notes'
    });
    notesInput.value = attendee?.notes || '';

    const isSelfInput = el('input', {
        type: 'checkbox',
        id: 'att-modal-self',
        checked: Boolean(attendee?.isSelf)
    });

    const errorBox = el('div', { className: 'banner banner-danger hidden', role: 'alert' });

    const formEl = el('form', {
        id: 'attendee-modal-form',
        onSubmit: async (e) => {
            e.preventDefault();
            errorBox.classList.add('hidden');

            const fullName = fullNameInput.value.trim();
            if (!fullName) {
                errorBox.textContent = 'Full name is required.';
                errorBox.classList.remove('hidden');
                fullNameInput.focus();
                return;
            }

            const payload = {
                fullName,
                nickname: nicknameInput.value.trim() || null,
                avatarColor: selectedColor,
                paymentHandle: handleInput.value.trim() || null,
                notes: isAdmin ? (notesInput.value.trim() || null) : null,
                isSelf: isAdmin ? Boolean(isSelfInput.checked) : false
            };

            saveBtn.disabled = true;
            saveBtn.textContent = isEdit ? 'Saving…' : 'Adding…';

            try {
                if (isEdit) {
                    await api.updateAttendee(attendee.attendeeId, payload);
                    showToast(`Updated ${fullName}.`, 'success');
                } else {
                    await api.createAttendee(payload);
                    showToast(`Added ${fullName}.`, 'success');
                }
                closeModal();
                await onSaved();
            } catch (err) {
                errorBox.textContent = err.message || 'Failed to save attendee.';
                errorBox.classList.remove('hidden');
            } finally {
                saveBtn.disabled = false;
                saveBtn.textContent = isEdit ? 'Save Changes' : 'Add Attendee';
            }
        }
    }, [
        errorBox,
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label', for: 'att-modal-name' }, 'Full Name *'),
            fullNameInput
        ]),
        el('div', { className: 'form-row' }, [
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'att-modal-nick' }, 'Nickname'),
                nicknameInput
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'att-modal-handle' }, 'Payment Handle'),
                handleInput
            ])
        ]),
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label' }, 'Avatar Color'),
            colorSwatches
        ]),
        isAdmin ? el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label', for: 'att-modal-notes' }, 'Notes'),
            notesInput
        ]) : null,
        isAdmin ? el('div', { className: 'form-group', style: { marginBottom: 0 } }, [
            el('label', { className: 'toggle-switch' }, [
                isSelfInput,
                el('span', {}, 'Mark as Self (Primary Organizer)')
            ])
        ]) : null
    ]);

    const saveBtn = el('button', {
        type: 'submit',
        form: 'attendee-modal-form',
        className: 'btn btn-primary'
    }, isEdit ? 'Save Changes' : 'Add Attendee');

    openModal({
        title: isEdit ? `Edit Attendee: ${attendee.fullName}` : 'Add Global Attendee',
        body: formEl,
        footer: [
            el('button', { type: 'button', className: 'btn btn-secondary', onClick: () => closeModal() }, 'Cancel'),
            saveBtn
        ]
    });
}

function confirmDeleteAttendee(attendee, onDeleted) {
    const deleteBtn = el('button', {
        type: 'button',
        className: 'btn btn-danger',
        onClick: async () => {
            deleteBtn.disabled = true;
            deleteBtn.textContent = 'Deleting…';
            try {
                await api.deleteAttendee(attendee.attendeeId);
                closeModal();
                showToast(`Deleted "${attendee.fullName}".`, 'success');
                await onDeleted();
            } catch (err) {
                closeModal();
                showToast(err.message || 'Cannot delete attendee with existing expenses or settlements.', 'error', 5000);
            }
        }
    }, 'Delete Attendee');

    openModal({
        title: 'Delete Attendee',
        body: el('div', {}, [
            el('p', {}, `Delete "${attendee.fullName}" from the global directory?`),
            el('p', { className: 'form-hint' }, 'Attendees referenced by expenses or settlements cannot be deleted; archive them instead.')
        ]),
        footer: [
            el('button', { type: 'button', className: 'btn btn-secondary', onClick: () => closeModal() }, 'Cancel'),
            deleteBtn
        ]
    });
}

export async function renderAttendeesView(container, context) {
    const { appState } = context;
    const isAdmin = Boolean(appState?.auth?.isAdmin);

    let showArchived = false;
    let searchQuery = '';
    let attendees = [];
    const eventCountByAttendee = new Map();

    async function loadData() {
        const [attRes, balRes] = await Promise.allSettled([
            api.getAttendees(isAdmin && showArchived),
            api.getGlobalBalances()
        ]);

        if (attRes.status === 'rejected') {
            throw attRes.reason;
        }
        attendees = Array.isArray(attRes.value) ? attRes.value : [];

        eventCountByAttendee.clear();
        if (balRes.status === 'fulfilled' && Array.isArray(balRes.value?.balances)) {
            for (const b of balRes.value.balances) {
                const count = Array.isArray(b.eventBreakdown) ? b.eventBreakdown.length : 0;
                eventCountByAttendee.set(b.attendeeId, count);
            }
        }
    }

    try {
        await loadData();
    } catch (err) {
        clearEl(container);
        container.appendChild(
            el('div', { className: 'card empty-state' }, [
                el('h2', { className: 'page-title' }, 'Unable to Load Attendees'),
                el('p', { className: 'page-subtitle' }, err.message || 'An unexpected error occurred.'),
                el('div', { style: { marginTop: '1rem' } }, [
                    el('button', {
                        type: 'button',
                        className: 'btn btn-primary',
                        onClick: () => renderAttendeesView(container, context)
                    }, 'Retry')
                ])
            ])
        );
        return;
    }

    const listGrid = el('div', { className: 'card-grid' });
    const countHint = el('span', { className: 'form-hint' });

    function renderDirectory() {
        clearEl(listGrid);
        const q = searchQuery.trim().toLowerCase();

        const filtered = attendees.filter((a) => {
            if (!q) {
                return true;
            }
            const hay = `${a.fullName || ''} ${a.nickname || ''} ${a.paymentHandle || ''}`.toLowerCase();
            return hay.includes(q);
        });

        countHint.textContent = `${filtered.length} of ${attendees.length} ${attendees.length === 1 ? 'person' : 'people'}`;

        if (filtered.length === 0) {
            listGrid.appendChild(
                el('div', { className: 'card empty-state', style: { gridColumn: '1 / -1' } }, [
                    el('h3', { className: 'card-title', style: { marginBottom: '0.4rem' } },
                        attendees.length === 0 ? 'No Attendees Yet' : 'No Matching Attendees'),
                    el('p', { className: 'page-subtitle' },
                        attendees.length === 0
                            ? 'Add people here so they can be included in events and expense splits.'
                            : 'Try a different search term.'),
                    attendees.length === 0 ? el('div', { style: { marginTop: '1rem' } }, [
                        el('button', {
                            type: 'button',
                            className: 'btn btn-primary',
                            onClick: () => openAttendeeModal({
                                attendee: null,
                                isAdmin,
                                onSaved: () => renderAttendeesView(container, context)
                            })
                        }, '+ Add Attendee')
                    ]) : null
                ])
            );
            return;
        }

        for (const a of filtered) {
            const evCount = eventCountByAttendee.get(a.attendeeId) || 0;

            const badges = el('div', { className: 'toolbar-group', style: { gap: '0.35rem' } }, [
                a.isSelf ? el('span', { className: 'badge badge-info' }, 'Self') : null,
                a.isArchived ? el('span', { className: 'badge badge-neutral' }, 'Archived') : null
            ]);

            const adminControls = isAdmin
                ? el('div', {
                    className: 'toolbar-group',
                    style: { marginTop: '0.35rem', paddingTop: '0.55rem', borderTop: '1px solid var(--border-color)' }
                }, [
                    el('button', {
                        type: 'button',
                        className: 'btn btn-secondary btn-xs',
                        onClick: () => openAttendeeModal({
                            attendee: a,
                            isAdmin,
                            onSaved: () => renderAttendeesView(container, context)
                        })
                    }, 'Edit'),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-secondary btn-xs',
                        onClick: async () => {
                            try {
                                await api.setAttendeeArchived(a.attendeeId, !a.isArchived);
                                showToast(
                                    a.isArchived ? `Unarchived ${a.fullName}.` : `Archived ${a.fullName}.`,
                                    'success'
                                );
                                await loadData();
                                renderDirectory();
                            } catch (err) {
                                showToast(err.message || 'Failed to update archive status.', 'error');
                            }
                        }
                    }, a.isArchived ? 'Unarchive' : 'Archive'),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-ghost btn-xs',
                        style: { color: 'var(--danger-text)' },
                        onClick: () => confirmDeleteAttendee(a, () => renderAttendeesView(container, context))
                    }, 'Delete')
                ])
                : null;

            const card = el('article', {
                className: 'card',
                style: {
                    display: 'flex',
                    flexDirection: 'column',
                    gap: '0.6rem',
                    opacity: a.isArchived ? '0.7' : '1'
                }
            }, [
                el('div', { className: 'card-header', style: { marginBottom: 0 } }, [
                    el('div', { className: 'toolbar-group', style: { gap: '0.65rem' } }, [
                        el('span', {
                            className: 'avatar',
                            style: { backgroundColor: a.avatarColor || '#2563EB' }
                        }, getInitials(a.fullName)),
                        el('div', {}, [
                            el('div', { style: { fontWeight: '700', fontSize: '1rem' } }, a.fullName),
                            a.nickname ? el('div', { className: 'form-hint' }, `"${a.nickname}"`) : null
                        ])
                    ]),
                    badges
                ]),
                el('div', {
                    style: {
                        display: 'flex',
                        justifyContent: 'space-between',
                        gap: '0.5rem',
                        fontSize: '0.86rem',
                        color: 'var(--text-secondary)'
                    }
                }, [
                    el('span', {}, a.paymentHandle ? `Pay: ${a.paymentHandle}` : 'No payment handle'),
                    el('span', { className: 'badge badge-neutral' }, `${evCount} ${evCount === 1 ? 'event' : 'events'}`)
                ]),
                isAdmin && a.notes
                    ? el('p', { className: 'form-hint', style: { margin: 0 } }, a.notes)
                    : null,
                adminControls
            ]);

            listGrid.appendChild(card);
        }
    }

    const searchInput = el('input', {
        type: 'search',
        className: 'form-control',
        placeholder: 'Search by name, nickname, or payment handle…',
        style: { minWidth: '240px', maxWidth: '340px' },
        onInput: (e) => {
            searchQuery = e.target.value;
            renderDirectory();
        }
    });

    const archivedToggle = isAdmin
        ? el('label', { className: 'toggle-switch' }, [
            el('input', {
                type: 'checkbox',
                checked: showArchived,
                onChange: async (e) => {
                    showArchived = e.target.checked;
                    try {
                        await loadData();
                        renderDirectory();
                    } catch (err) {
                        showToast(err.message || 'Failed to reload attendees.', 'error');
                    }
                }
            }),
            el('span', {}, 'Show Archived')
        ])
        : null;

    const pageHeader = el('div', { className: 'page-header' }, [
        el('div', {}, [
            el('h1', { className: 'page-title' }, 'Attendees'),
            el('p', { className: 'page-subtitle' }, 'Global people directory used across events and settlements.')
        ]),
        el('div', { className: 'page-actions' }, [
            el('button', {
                type: 'button',
                className: 'btn btn-primary',
                onClick: () => openAttendeeModal({
                    attendee: null,
                    isAdmin,
                    onSaved: () => renderAttendeesView(container, context)
                })
            }, '+ Add Attendee')
        ])
    ]);

    const toolbar = el('div', { className: 'toolbar' }, [
        el('div', { className: 'toolbar-group' }, [searchInput, archivedToggle]),
        countHint
    ]);

    clearEl(container);
    container.appendChild(pageHeader);
    container.appendChild(toolbar);
    container.appendChild(listGrid);
    renderDirectory();
}
