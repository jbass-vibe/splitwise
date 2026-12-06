import { api } from '../api.js';
import {
    el,
    clearEl,
    formatMinor,
    formatUsdCents,
    formatDate,
    getInitials
} from '../formatters.js';
import { openModal, closeModal } from '../components/modal.js';
import { showToast } from '../components/toast.js';
import { openSettlementModal } from '../components/settlementModal.js';

function balanceClass(cents) {
    if (cents > 0) return 'balance-positive';
    if (cents < 0) return 'balance-negative';
    return 'balance-neutral';
}

function formatSignedUsd(cents) {
    return (cents > 0 ? '+' : '') + formatUsdCents(cents);
}

async function copyGlobalSummaryWithFallback(text) {
    let copied = false;
    if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
        try {
            await navigator.clipboard.writeText(text);
            copied = true;
            showToast('Global summary copied to clipboard.', 'success');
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
            title: 'Global Balances Text Summary',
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

export async function renderGlobalBalancesView(container, context) {
    const { appState } = context;
    const isAdmin = Boolean(appState?.auth?.isAdmin);
    const currencies = appState?.currencies || [];

    const expandedIds = new Set();
    let globalData = null;
    let globalSettlements = [];
    let attendees = [];

    async function loadData() {
        const requests = [api.getGlobalBalances()];
        if (isAdmin) {
            requests.push(api.getGlobalSettlements(), api.getAttendees(false));
        }
        const results = await Promise.all(requests);
        globalData = results[0];
        if (isAdmin) {
            globalSettlements = results[1] || [];
            attendees = results[2] || [];
        }
    }

    try {
        await loadData();
    } catch (err) {
        clearEl(container);
        container.appendChild(
            el('div', { className: 'card empty-state' }, [
                el('h2', { className: 'page-title' }, 'Unable to Load Global Balances'),
                el('p', { className: 'page-subtitle' }, err.message || 'An unexpected error occurred.')
            ])
        );
        return;
    }

    async function refreshAndRender() {
        await loadData();
        renderView();
    }

    function renderView() {
        clearEl(container);

        const balances = globalData?.balances || [];
        const transfers = globalData?.suggestedTransfers || [];
        const includedCount = (globalData?.includedEventIds || []).length;
        const pendingCount = globalData?.totalPendingRateCount || 0;

        const headerActions = [
            el('button', {
                type: 'button',
                className: 'btn btn-secondary',
                onClick: async () => {
                    try {
                        const text = await api.getGlobalSummaryText();
                        await copyGlobalSummaryWithFallback(text);
                    } catch (err) {
                        showToast(err.message || 'Failed to generate global summary.', 'error');
                    }
                }
            }, 'Copy Global Text Summary')
        ];

        if (isAdmin) {
            headerActions.push(
                el('button', {
                    type: 'button',
                    className: 'btn btn-primary',
                    onClick: () => openSettlementModal({
                        mode: 'global',
                        attendees,
                        appState,
                        onSaved: refreshAndRender
                    })
                }, '+ Record Global Settlement')
            );
        }

        const header = el('div', { className: 'page-header' }, [
            el('div', {}, [
                el('h1', { className: 'page-title' }, 'Global Balances'),
                el('p', { className: 'page-subtitle' },
                    isAdmin
                        ? `Cross-event roll-up across ${includedCount} non-archived event(s).`
                        : `Guest Mode — showing balances across ${includedCount} Guest-visible event(s).`)
            ]),
            el('div', { className: 'page-actions' }, headerActions)
        ]);

        container.appendChild(header);

        if (pendingCount > 0) {
            container.appendChild(
                el('div', { className: 'banner banner-warning' },
                    `⚠ ${pendingCount} foreign-currency expense(s) across included events have Pending Exchange Rates and are excluded from USD balances until resolved.`)
            );
        }

        // Who Pays Whom (Global Minimum-Transfer Plan)
        const transfersCard = el('div', { className: 'card', style: { marginBottom: '1rem' } }, [
            el('div', { className: 'card-header' }, [
                el('h2', { className: 'card-title' }, 'Global Who Pays Whom (Minimum Transfers)'),
                el('span', { className: 'badge badge-info' }, `${transfers.length} transfer(s)`)
            ]),
            transfers.length === 0
                ? el('p', { className: 'form-hint', style: { margin: '0' } }, 'Everyone is settled up globally!')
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
                            isAdmin
                                ? el('button', {
                                    type: 'button',
                                    className: 'btn btn-xs btn-primary',
                                    onClick: () => openSettlementModal({
                                        mode: 'global',
                                        attendees,
                                        prefill: t,
                                        appState,
                                        onSaved: refreshAndRender
                                    })
                                }, 'Record Global Settlement')
                                : null
                        ])
                    ])
                ))
        ]);
        container.appendChild(transfersCard);

        // Global Per-Attendee Balances with Expandable Per-Event Breakdown
        const tbody = el('tbody', {});
        if (balances.length === 0) {
            tbody.appendChild(
                el('tr', {}, el('td', { colSpan: '6', style: { textAlign: 'center', padding: '1.5rem' } }, 'No global balances to display yet.'))
            );
        } else {
            for (const b of balances) {
                const isExpanded = expandedIds.has(b.attendeeId);
                const breakdown = b.eventBreakdown || [];

                tbody.appendChild(
                    el('tr', {}, [
                        el('td', {}, [
                            el('button', {
                                type: 'button',
                                className: 'btn btn-xs btn-ghost',
                                'aria-expanded': String(isExpanded),
                                title: 'Toggle per-event breakdown',
                                onClick: () => {
                                    if (expandedIds.has(b.attendeeId)) {
                                        expandedIds.delete(b.attendeeId);
                                    } else {
                                        expandedIds.add(b.attendeeId);
                                    }
                                    renderView();
                                }
                            }, isExpanded ? '▾' : '▸')
                        ]),
                        el('td', {}, [
                            el('div', { style: { display: 'flex', alignItems: 'center', gap: '0.5rem' } }, [
                                el('span', {
                                    className: 'avatar avatar-sm',
                                    style: { backgroundColor: b.avatarColor || '#2563EB' }
                                }, getInitials(b.fullName)),
                                el('div', {}, [
                                    el('div', { style: { fontWeight: '600' } }, b.fullName),
                                    el('div', { className: 'form-hint' }, `${breakdown.length} event(s)`)
                                ])
                            ])
                        ]),
                        el('td', {
                            className: `amount-cell ${balanceClass(b.eventsNetUsdCents)}`,
                            style: { textAlign: 'right' }
                        }, formatSignedUsd(b.eventsNetUsdCents)),
                        el('td', { className: 'amount-cell', style: { textAlign: 'right' } }, formatUsdCents(b.globalSettlementsSentUsdCents)),
                        el('td', { className: 'amount-cell', style: { textAlign: 'right' } }, formatUsdCents(b.globalSettlementsReceivedUsdCents)),
                        el('td', {
                            className: `amount-cell ${balanceClass(b.globalNetUsdCents)}`,
                            style: { textAlign: 'right' }
                        }, formatSignedUsd(b.globalNetUsdCents))
                    ])
                );

                if (isExpanded) {
                    tbody.appendChild(
                        el('tr', { style: { background: 'var(--bg-subtle)' } }, [
                            el('td', { colSpan: '6', style: { padding: '0.65rem 1rem 0.75rem 2.75rem' } }, [
                                breakdown.length === 0
                                    ? el('span', { className: 'form-hint' }, 'No per-event activity.')
                                    : el('div', { style: { display: 'flex', flexDirection: 'column', gap: '0.3rem' } }, breakdown.map((ev) =>
                                        el('div', {
                                            style: { display: 'flex', justifyContent: 'space-between', alignItems: 'center', fontSize: '0.85rem' }
                                        }, [
                                            el('a', { href: `#/events/${ev.eventId}` }, ev.eventName),
                                            el('span', {
                                                className: `amount-cell ${balanceClass(ev.netBalanceUsdCents)}`
                                            }, formatSignedUsd(ev.netBalanceUsdCents))
                                        ])
                                    ))
                            ])
                        ])
                    );
                }
            }
        }

        container.appendChild(
            el('div', { className: 'card', style: { marginBottom: '1rem', padding: '0' } }, [
                el('div', { className: 'card-header', style: { padding: '1rem 1.15rem 0.5rem', marginBottom: '0' } }, [
                    el('h2', { className: 'card-title' }, 'Attendee Global Ledger'),
                    el('span', { className: 'form-hint' }, 'Expand any row for per-event breakdown')
                ]),
                el('div', { className: 'table-wrap', style: { border: 'none' } }, [
                    el('table', { className: 'data-table' }, [
                        el('thead', {}, el('tr', {}, [
                            el('th', { style: { width: '36px' } }, ''),
                            el('th', {}, 'Attendee'),
                            el('th', { style: { textAlign: 'right' } }, 'Events Net'),
                            el('th', { style: { textAlign: 'right' } }, 'Global Sent'),
                            el('th', { style: { textAlign: 'right' } }, 'Global Received'),
                            el('th', { style: { textAlign: 'right' } }, 'Global Net')
                        ])),
                        tbody
                    ])
                ])
            ])
        );

        // Admin-only Global Settlements History
        if (isAdmin) {
            const historyCard = el('div', { className: 'card' }, [
                el('div', { className: 'card-header' }, [
                    el('h2', { className: 'card-title' }, `Global Settlements History (${globalSettlements.length})`),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-sm btn-secondary',
                        onClick: () => openSettlementModal({
                            mode: 'global',
                            attendees,
                            appState,
                            onSaved: refreshAndRender
                        })
                    }, '+ Record Global Settlement')
                ]),
                globalSettlements.length === 0
                    ? el('p', { className: 'form-hint', style: { margin: '0' } }, 'No global cross-event settlements recorded yet.')
                    : el('div', { className: 'table-wrap' }, [
                        el('table', { className: 'data-table' }, [
                            el('thead', {}, el('tr', {}, [
                                el('th', {}, 'Date'),
                                el('th', {}, 'From → To'),
                                el('th', {}, 'Method'),
                                el('th', { style: { textAlign: 'right' } }, 'Amount'),
                                el('th', { style: { textAlign: 'right' } }, 'Actions')
                            ])),
                            el('tbody', {}, globalSettlements.map((s) =>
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
                                    el('td', { style: { textAlign: 'right', whiteSpace: 'nowrap' } }, [
                                        el('div', { className: 'toolbar-group', style: { justifyContent: 'flex-end' } }, [
                                            el('button', {
                                                type: 'button',
                                                className: 'btn btn-xs btn-secondary',
                                                onClick: () => openSettlementModal({
                                                    mode: 'global',
                                                    attendees,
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
                                                        showToast('Global settlement deleted.', 'info');
                                                        await refreshAndRender();
                                                    } catch (err) {
                                                        showToast(err.message || 'Failed to delete settlement.', 'error');
                                                    }
                                                }
                                            }, 'Delete')
                                        ])
                                    ])
                                ])
                            ))
                        ])
                    ])
            ]);
            container.appendChild(historyCard);
        }
    }

    renderView();
}
