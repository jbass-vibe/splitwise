import { api } from '../api.js';
import { el, clearEl, formatDateRange, formatUsdCents } from '../formatters.js';
import { openModal, closeModal } from '../components/modal.js';
import { showToast } from '../components/toast.js';
import { openEventModal } from '../components/eventModal.js';

function statusBadge(status) {
    const normalized = (status || 'Active').toLowerCase();
    if (normalized === 'settled') {
        return el('span', { className: 'badge badge-success' }, 'Settled');
    }
    if (normalized === 'archived') {
        return el('span', { className: 'badge badge-neutral' }, 'Archived');
    }
    return el('span', { className: 'badge badge-info' }, 'Active');
}

function confirmDeleteEvent(ev, onDeleted) {
    const deleteBtn = el('button', {
        type: 'button',
        className: 'btn btn-danger',
        onClick: async () => {
            deleteBtn.disabled = true;
            deleteBtn.textContent = 'Deleting…';
            try {
                await api.deleteEvent(ev.eventId);
                closeModal();
                showToast(`Deleted "${ev.name}".`, 'success');
                await onDeleted();
            } catch (err) {
                showToast(err.message || 'Failed to delete event.', 'error');
                deleteBtn.disabled = false;
                deleteBtn.textContent = 'Delete Event';
            }
        }
    }, 'Delete Event');

    openModal({
        title: 'Delete Event',
        body: el('div', {}, [
            el('p', {}, `Are you sure you want to delete "${ev.name}"?`),
            el('p', { className: 'form-hint' }, 'A backup snapshot is taken before deletion. Events with recorded expenses or settlements cannot be deleted until cleared.')
        ]),
        footer: [
            el('button', { type: 'button', className: 'btn btn-secondary', onClick: () => closeModal() }, 'Cancel'),
            deleteBtn
        ]
    });
}

export async function renderEventsView(container, context) {
    const { appState, openAdminAuthModal, getCurrencyInfo } = context;
    const isAdmin = Boolean(appState?.auth?.isAdmin);

    let events = [];
    try {
        events = await api.getEvents();
    } catch (err) {
        clearEl(container);
        container.appendChild(
            el('div', { className: 'card empty-state' }, [
                el('h2', { className: 'page-title' }, 'Unable to Load Events'),
                el('p', { className: 'page-subtitle' }, err.message || 'An unexpected error occurred.'),
                el('div', { style: { marginTop: '1rem' } }, [
                    el('button', {
                        type: 'button',
                        className: 'btn btn-primary',
                        onClick: () => renderEventsView(container, context)
                    }, 'Retry')
                ])
            ])
        );
        return;
    }

    let searchQuery = '';
    let statusFilter = 'ALL';

    const gridEl = el('div', { className: 'card-grid' });

    function renderGrid() {
        clearEl(gridEl);
        const q = searchQuery.trim().toLowerCase();

        const filtered = events.filter((ev) => {
            if (statusFilter !== 'ALL' && (ev.status || 'Active').toUpperCase() !== statusFilter) {
                return false;
            }
            if (q) {
                const hay = `${ev.name || ''} ${ev.description || ''} ${ev.defaultCurrencyCode || ''}`.toLowerCase();
                return hay.includes(q);
            }
            return true;
        });

        if (filtered.length === 0) {
            gridEl.appendChild(
                el('div', { className: 'card empty-state', style: { gridColumn: '1 / -1' } }, [
                    el('h3', { className: 'card-title', style: { marginBottom: '0.4rem' } },
                        events.length === 0 ? 'No Events Yet' : 'No Matching Events'),
                    el('p', { className: 'page-subtitle' },
                        events.length === 0
                            ? (isAdmin
                                ? 'Create your first trip or shared event to start tracking expenses.'
                                : 'No guest-visible events are published yet.')
                            : 'Try clearing your search or status filter.'),
                    events.length === 0 ? el('div', { style: { marginTop: '1rem' } }, [
                        isAdmin
                            ? el('button', {
                                type: 'button',
                                className: 'btn btn-primary',
                                onClick: () => openEventModal({
                                    event: null,
                                    appState,
                                    onSaved: () => renderEventsView(container, context)
                                })
                            }, '+ Create First Event')
                            : el('button', {
                                type: 'button',
                                className: 'btn btn-secondary',
                                onClick: () => openAdminAuthModal()
                            }, 'Admin Sign In')
                    ]) : null
                ])
            );
            return;
        }

        for (const ev of filtered) {
            const currencyInfo = typeof getCurrencyInfo === 'function'
                ? getCurrencyInfo(ev.defaultCurrencyCode)
                : { code: ev.defaultCurrencyCode || 'USD', symbol: ev.defaultCurrencyCode || 'USD' };

            const hiddenBadge = isAdmin && !ev.isGuestVisible
                ? el('span', { className: 'badge badge-neutral' }, 'Hidden from Guests')
                : null;

            const pendingBadge = ev.pendingRateCount > 0
                ? el('span', { className: 'badge badge-warning' }, `${ev.pendingRateCount} pending rate${ev.pendingRateCount === 1 ? '' : 's'}`)
                : null;

            const headerBadges = el('div', { className: 'toolbar-group', style: { gap: '0.35rem' } }, [
                statusBadge(ev.status),
                pendingBadge,
                hiddenBadge
            ]);

            let visibilityControl = null;
            if (isAdmin) {
                const visCheckbox = el('input', {
                    type: 'checkbox',
                    checked: Boolean(ev.isGuestVisible),
                    onChange: async (e) => {
                        const nextVal = e.target.checked;
                        visCheckbox.disabled = true;
                        try {
                            await api.setEventVisibility(ev.eventId, nextVal);
                            ev.isGuestVisible = nextVal;
                            showToast(
                                nextVal
                                    ? `"${ev.name}" is now visible to Guests.`
                                    : `"${ev.name}" is now hidden from Guests.`,
                                'success'
                            );
                            renderGrid();
                        } catch (err) {
                            visCheckbox.checked = !nextVal;
                            visCheckbox.disabled = false;
                            showToast(err.message || 'Failed to update visibility.', 'error');
                        }
                    }
                });

                visibilityControl = el('label', {
                    className: 'toggle-switch',
                    title: 'Toggle whether Guests can view and add expenses to this event'
                }, [
                    visCheckbox,
                    el('span', {}, 'Guest Visible')
                ]);
            }

            const cardActions = el('div', {
                className: 'toolbar',
                style: { marginBottom: 0, marginTop: 'auto', paddingTop: '0.5rem', borderTop: '1px solid var(--border-color)' }
            }, [
                el('div', { className: 'toolbar-group' }, [
                    el('a', {
                        href: `#/events/${ev.eventId}`,
                        className: 'btn btn-primary btn-sm'
                    }, 'Open Event'),
                    isAdmin ? el('button', {
                        type: 'button',
                        className: 'btn btn-secondary btn-sm',
                        onClick: () => openEventModal({
                            event: ev,
                            appState,
                            onSaved: () => renderEventsView(container, context)
                        })
                    }, 'Edit') : null,
                    isAdmin ? el('button', {
                        type: 'button',
                        className: 'btn btn-ghost btn-sm',
                        style: { color: 'var(--danger-text)' },
                        onClick: () => confirmDeleteEvent(ev, () => renderEventsView(container, context))
                    }, 'Delete') : null
                ]),
                visibilityControl
            ]);

            const card = el('article', { className: 'card event-card' }, [
                el('div', { className: 'card-header', style: { marginBottom: '0.25rem' } }, [
                    el('a', {
                        href: `#/events/${ev.eventId}`,
                        className: 'card-title',
                        style: { color: 'var(--text-primary)' }
                    }, ev.name),
                    headerBadges
                ]),
                ev.description
                    ? el('p', { className: 'page-subtitle', style: { margin: 0 } }, ev.description)
                    : null,
                el('div', {
                    style: {
                        display: 'grid',
                        gridTemplateColumns: '1fr 1fr',
                        gap: '0.45rem 0.75rem',
                        fontSize: '0.86rem',
                        color: 'var(--text-secondary)'
                    }
                }, [
                    el('div', {}, [
                        el('div', { className: 'stat-label' }, 'Dates'),
                        el('div', { style: { color: 'var(--text-primary)', fontWeight: '500' } }, formatDateRange(ev.startDate, ev.endDate))
                    ]),
                    el('div', {}, [
                        el('div', { className: 'stat-label' }, 'Currency'),
                        el('div', { style: { color: 'var(--text-primary)', fontWeight: '600' } }, `${currencyInfo.code} (${currencyInfo.symbol})`)
                    ]),
                    el('div', {}, [
                        el('div', { className: 'stat-label' }, 'Total Spend'),
                        el('div', { className: 'amount-cell', style: { color: 'var(--text-primary)' } },
                            `${formatUsdCents(ev.totalSpendUsdCents)} · ${ev.expenseCount} exp`)
                    ]),
                    el('div', {}, [
                        el('div', { className: 'stat-label' }, 'Attendees'),
                        el('div', { style: { color: 'var(--text-primary)', fontWeight: '500' } },
                            `${ev.attendeeCount} ${ev.attendeeCount === 1 ? 'person' : 'people'}`)
                    ])
                ]),
                cardActions
            ]);

            gridEl.appendChild(card);
        }
    }

    const searchInput = el('input', {
        type: 'search',
        className: 'form-control',
        placeholder: 'Filter events by name or currency…',
        style: { minWidth: '220px', maxWidth: '320px' },
        onInput: (e) => {
            searchQuery = e.target.value;
            renderGrid();
        }
    });

    const statusSelect = el('select', {
        className: 'form-select',
        style: { width: 'auto' },
        'aria-label': 'Filter by event status',
        onChange: (e) => {
            statusFilter = e.target.value;
            renderGrid();
        }
    }, [
        el('option', { value: 'ALL' }, 'All Statuses'),
        el('option', { value: 'ACTIVE' }, 'Active'),
        el('option', { value: 'SETTLED' }, 'Settled'),
        el('option', { value: 'ARCHIVED' }, 'Archived')
    ]);

    const pageHeader = el('div', { className: 'page-header' }, [
        el('div', {}, [
            el('h1', { className: 'page-title' }, 'Events'),
            el('p', { className: 'page-subtitle' }, isAdmin
                ? 'Manage shared trips, guest visibility, expenses, and CSV imports.'
                : 'Open an event to view balances, add expenses, or record a settlement.')
        ]),
        el('div', { className: 'page-actions' }, [
            el('a', { href: '#/balances', className: 'btn btn-secondary' }, 'Global Balances'),
            isAdmin ? el('button', {
                type: 'button',
                className: 'btn btn-primary',
                onClick: () => openEventModal({
                    event: null,
                    appState,
                    onSaved: () => renderEventsView(container, context)
                })
            }, '+ New Event') : null
        ])
    ]);

    const toolbar = events.length > 0
        ? el('div', { className: 'toolbar' }, [
            el('div', { className: 'toolbar-group' }, [searchInput, statusSelect]),
            el('span', { className: 'form-hint' }, `${events.length} ${events.length === 1 ? 'event' : 'events'} total`)
        ])
        : null;

    clearEl(container);
    container.appendChild(pageHeader);
    if (toolbar) {
        container.appendChild(toolbar);
    }
    container.appendChild(gridEl);
    renderGrid();
}
