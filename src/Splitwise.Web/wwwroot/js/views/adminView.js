import { api } from '../api.js';
import { el, clearEl, formatDate } from '../formatters.js';
import { openModal, closeModal } from '../components/modal.js';
import { showToast } from '../components/toast.js';

function formatBytes(bytes) {
    const num = Number(bytes);
    if (!Number.isFinite(num) || num < 0) {
        return '—';
    }
    if (num < 1024) {
        return `${num} B`;
    }
    if (num < 1024 * 1024) {
        return `${(num / 1024).toFixed(1)} KB`;
    }
    return `${(num / (1024 * 1024)).toFixed(2)} MB`;
}

function formatUtcTimestamp(isoStr) {
    if (!isoStr) {
        return '—';
    }
    const dt = new Date(isoStr);
    if (Number.isNaN(dt.getTime())) {
        return isoStr;
    }
    return dt.toLocaleString('en-US', {
        year: 'numeric',
        month: 'short',
        day: 'numeric',
        hour: '2-digit',
        minute: '2-digit',
        second: '2-digit'
    });
}

function outcomeBadgeClass(outcome) {
    const val = (outcome || '').toLowerCase();
    if (val === 'success' || val === 'ok') {
        return 'badge badge-success';
    }
    if (val === 'failure' || val === 'failed' || val === 'denied' || val === 'error') {
        return 'badge badge-danger';
    }
    return 'badge badge-neutral';
}

export async function renderAdminView(container, context) {
    const { appState, openAdminAuthModal } = context;

    if (!appState?.auth?.isAdmin) {
        clearEl(container);
        container.appendChild(
            el('div', { className: 'card empty-state' }, [
                el('h2', { className: 'page-title' }, 'Admin Panel'),
                el('p', { className: 'page-subtitle' }, 'Administrator sign-in is required to access presets, backups, and security logs.'),
                el('div', { className: 'page-actions', style: { justifyContent: 'center', marginTop: '1rem' } }, [
                    el('button', {
                        type: 'button',
                        className: 'btn btn-primary',
                        onClick: () => openAdminAuthModal()
                    }, 'Admin Sign In'),
                    el('a', { href: '#/events', className: 'btn btn-secondary' }, 'Back to Events')
                ])
            ])
        );
        return;
    }

    const state = {
        activeTab: 'accounts',
        accounts: [],
        attendees: [],
        backups: [],
        auditLogs: [],
        auditOffset: 0,
        auditLimit: 50,
        auditEventType: ''
    };

    try {
        const [accounts, attendees, backups, auditLogs] = await Promise.all([
            api.getImportAccounts(),
            api.getAttendees(false),
            api.getBackups(),
            api.getAuditLogs({ limit: state.auditLimit, offset: state.auditOffset })
        ]);
        state.accounts = Array.isArray(accounts) ? accounts : [];
        state.attendees = Array.isArray(attendees) ? attendees : [];
        state.backups = Array.isArray(backups) ? backups : [];
        state.auditLogs = Array.isArray(auditLogs) ? auditLogs : [];
    } catch (err) {
        clearEl(container);
        container.appendChild(
            el('div', { className: 'card empty-state' }, [
                el('h2', { className: 'page-title' }, 'Failed to Load Admin Panel'),
                el('p', { className: 'page-subtitle' }, err?.message || 'Could not load admin data.'),
                el('button', {
                    type: 'button',
                    className: 'btn btn-secondary',
                    style: { marginTop: '1rem' },
                    onClick: () => renderAdminView(container, context)
                }, 'Retry')
            ])
        );
        return;
    }

    const bodySlot = el('div');

    function openRestoreModal(backup) {
        const passInput = el('input', {
            type: 'password',
            id: 'restore-admin-password',
            className: 'form-control',
            placeholder: 'Enter Admin passphrase to confirm',
            autocomplete: 'current-password',
            required: true
        });
        const errorBox = el('div', { className: 'banner banner-danger hidden', role: 'alert' });
        let restoring = false;

        const confirmBtn = el('button', {
            type: 'button',
            className: 'btn btn-danger',
            onClick: () => form.requestSubmit()
        }, 'Restore Snapshot');

        const form = el('form', {
            onSubmit: async (e) => {
                e.preventDefault();
                if (restoring) {
                    return;
                }
                const adminPassword = passInput.value;
                if (!adminPassword) {
                    clearEl(errorBox);
                    errorBox.appendChild(el('span', {}, 'Admin passphrase is required.'));
                    errorBox.classList.remove('hidden');
                    return;
                }

                restoring = true;
                confirmBtn.disabled = true;
                confirmBtn.textContent = 'Restoring…';
                errorBox.classList.add('hidden');

                try {
                    await api.restoreBackup(backup.fileName, adminPassword);
                    showToast(`Database restored from ${backup.fileName}.`, 'success');
                    closeModal();
                    state.backups = await api.getBackups();
                    state.auditLogs = await api.getAuditLogs({ limit: state.auditLimit, offset: 0, eventType: state.auditEventType });
                    renderTabContent();
                } catch (err) {
                    clearEl(errorBox);
                    errorBox.appendChild(el('span', {}, err?.message || 'Restore failed.'));
                    errorBox.classList.remove('hidden');
                } finally {
                    restoring = false;
                    confirmBtn.disabled = false;
                    confirmBtn.textContent = 'Restore Snapshot';
                }
            }
        }, [
            el('div', { className: 'banner banner-warning' }, [
                el('span', {}, `Restoring "${backup.fileName}" replaces all events, expenses, attendees, and settlements with the snapshot contents. A pre-restore safety backup will be created automatically, and Admin accounts/audit logs are preserved.`)
            ]),
            errorBox,
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'restore-admin-password' }, 'Admin Passphrase Step-Up'),
                passInput
            ])
        ]);

        openModal({
            title: 'Confirm Database Restore',
            body: form,
            footer: [
                el('button', {
                    type: 'button',
                    className: 'btn btn-secondary',
                    onClick: () => closeModal()
                }, 'Cancel'),
                confirmBtn
            ]
        });
    }

    function renderAccountsTab() {
        const labelInput = el('input', {
            type: 'text',
            id: 'preset-account-label',
            className: 'form-control',
            placeholder: 'e.g. Chase Sapphire Reserve',
            required: true
        });
        const instSelect = el('select', { id: 'preset-institution', className: 'form-select' }, [
            el('option', { value: 'Chase' }, 'Chase'),
            el('option', { value: 'Amex' }, 'Amex'),
            el('option', { value: 'Citibank' }, 'Citibank')
        ]);
        const payerSelect = el('select', { id: 'preset-default-payer', className: 'form-select' }, [
            el('option', { value: '' }, '— None —'),
            ...state.attendees.map((a) =>
                el('option', { value: String(a.attendeeId) }, a.nickname ? `${a.fullName} (${a.nickname})` : a.fullName)
            )
        ]);

        const createForm = el('form', {
            className: 'card',
            style: { marginBottom: '1rem' },
            onSubmit: async (e) => {
                e.preventDefault();
                const accountLabel = labelInput.value.trim();
                const institution = instSelect.value;
                const defaultPayerAttendeeId = payerSelect.value ? Number(payerSelect.value) : null;

                if (!accountLabel) {
                    showToast('Account label is required.', 'warning');
                    return;
                }

                try {
                    await api.createImportAccount({
                        accountLabel,
                        institution,
                        defaultPayerAttendeeId
                    });
                    showToast(`Saved preset "${accountLabel}".`, 'success');
                    state.accounts = await api.getImportAccounts();
                    renderTabContent();
                } catch (err) {
                    showToast(err?.message || 'Failed to create import account preset.', 'error');
                }
            }
        }, [
            el('div', { className: 'card-header' }, [
                el('h3', { className: 'card-title' }, 'Add Saved Card / Account Preset')
            ]),
            el('div', { className: 'form-row' }, [
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'preset-account-label' }, 'Account Label'),
                    labelInput
                ]),
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'preset-institution' }, 'Institution'),
                    instSelect
                ]),
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'preset-default-payer' }, 'Default Payer'),
                    payerSelect
                ])
            ]),
            el('div', { style: { display: 'flex', justifyContent: 'flex-end' } }, [
                el('button', { type: 'submit', className: 'btn btn-primary btn-sm' }, '+ Save Preset')
            ])
        ]);

        const listCard = el('div', { className: 'card' }, [
            el('div', { className: 'card-header' }, [
                el('h3', { className: 'card-title' }, `Saved Import Account Presets (${state.accounts.length})`),
                el('span', { className: 'badge badge-admin' }, 'Admin Only')
            ]),
            state.accounts.length === 0
                ? el('p', { className: 'page-subtitle' }, 'No saved import account presets yet. Add one above for faster CSV staging.')
                : el('div', { className: 'table-wrap' }, [
                    el('table', { className: 'data-table' }, [
                        el('thead', {}, el('tr', {}, [
                            el('th', {}, 'Account Label'),
                            el('th', {}, 'Institution'),
                            el('th', {}, 'Default Payer'),
                            el('th', {}, 'Created'),
                            el('th', {}, 'Actions')
                        ])),
                        el('tbody', {}, state.accounts.map((acc) =>
                            el('tr', {}, [
                                el('td', { style: { fontWeight: '600' } }, acc.accountLabel),
                                el('td', {}, el('span', { className: 'badge badge-info' }, acc.institution)),
                                el('td', {}, acc.defaultPayerName || '—'),
                                el('td', {}, formatDate(acc.createdAt)),
                                el('td', {}, [
                                    el('button', {
                                        type: 'button',
                                        className: 'btn btn-danger btn-xs',
                                        onClick: async () => {
                                            try {
                                                await api.deleteImportAccount(acc.importAccountId);
                                                showToast(`Deleted preset "${acc.accountLabel}".`, 'info');
                                                state.accounts = await api.getImportAccounts();
                                                renderTabContent();
                                            } catch (err) {
                                                showToast(err?.message || 'Failed to delete preset.', 'error');
                                            }
                                        }
                                    }, 'Delete')
                                ])
                            ])
                        ))
                    ])
                ])
        ]);

        return el('div', {}, [createForm, listCard]);
    }

    function renderBackupsTab() {
        const snapshotBtn = el('button', {
            type: 'button',
            className: 'btn btn-primary btn-sm',
            onClick: async () => {
                snapshotBtn.disabled = true;
                snapshotBtn.textContent = 'Creating…';
                try {
                    const res = await api.createBackup();
                    showToast(`Created snapshot: ${res?.fileName || 'backup'}`, 'success');
                    state.backups = await api.getBackups();
                    renderTabContent();
                } catch (err) {
                    showToast(err?.message || 'Failed to create snapshot.', 'error');
                } finally {
                    snapshotBtn.disabled = false;
                    snapshotBtn.textContent = 'Create Snapshot Now';
                }
            }
        }, 'Create Snapshot Now');

        return el('div', { className: 'card' }, [
            el('div', { className: 'card-header' }, [
                el('div', {}, [
                    el('h3', { className: 'card-title' }, `SQLite Backups (${state.backups.length})`),
                    el('p', { className: 'page-subtitle' }, 'Online VACUUM INTO snapshots. Restoring requires your Admin passphrase.')
                ]),
                snapshotBtn
            ]),
            state.backups.length === 0
                ? el('p', { className: 'page-subtitle' }, 'No SQLite backup snapshots found yet.')
                : el('div', { className: 'table-wrap' }, [
                    el('table', { className: 'data-table' }, [
                        el('thead', {}, el('tr', {}, [
                            el('th', {}, 'Snapshot File'),
                            el('th', {}, 'Size'),
                            el('th', {}, 'Created (Local)'),
                            el('th', {}, 'Actions')
                        ])),
                        el('tbody', {}, state.backups.map((b) =>
                            el('tr', {}, [
                                el('td', { style: { fontFamily: 'var(--font-mono)', fontSize: '0.84rem' } }, b.fileName),
                                el('td', {}, formatBytes(b.sizeBytes)),
                                el('td', {}, formatUtcTimestamp(b.createdUtc)),
                                el('td', {}, [
                                    el('button', {
                                        type: 'button',
                                        className: 'btn btn-secondary btn-xs',
                                        onClick: () => openRestoreModal(b)
                                    }, 'Restore')
                                ])
                            ])
                        ))
                    ])
                ])
        ]);
    }

    function renderSecurityTab() {
        const currentInput = el('input', {
            type: 'password',
            id: 'admin-cur-pass',
            className: 'form-control',
            autocomplete: 'current-password',
            required: true
        });
        const newInput = el('input', {
            type: 'password',
            id: 'admin-new-pass',
            className: 'form-control',
            placeholder: '12–128 characters (spaces allowed)',
            autocomplete: 'new-password',
            required: true
        });
        const confirmInput = el('input', {
            type: 'password',
            id: 'admin-confirm-new-pass',
            className: 'form-control',
            autocomplete: 'new-password',
            required: true
        });
        const submitBtn = el('button', { type: 'submit', className: 'btn btn-primary' }, 'Update Admin Passphrase');

        return el('div', { className: 'card', style: { maxWidth: '560px' } }, [
            el('div', { className: 'card-header' }, [
                el('h3', { className: 'card-title' }, 'Change Admin Passphrase')
            ]),
            el('p', { className: 'page-subtitle', style: { marginBottom: '1rem' } },
                'Rotating the passphrase updates your SecurityStamp and invalidates all other active Admin sessions.'),
            el('form', {
                onSubmit: async (e) => {
                    e.preventDefault();
                    const currentPassword = currentInput.value;
                    const newPassword = newInput.value;
                    const confirm = confirmInput.value;

                    if (!currentPassword || !newPassword) {
                        showToast('Both current and new passphrases are required.', 'warning');
                        return;
                    }
                    if (newPassword.length < 12 || newPassword.length > 128) {
                        showToast('New passphrase must be 12–128 characters.', 'warning');
                        return;
                    }
                    if (newPassword !== confirm) {
                        showToast('New passphrases do not match.', 'warning');
                        return;
                    }

                    submitBtn.disabled = true;
                    submitBtn.textContent = 'Updating…';
                    try {
                        await api.changeAdminPassword({ currentPassword, newPassword });
                        currentInput.value = '';
                        newInput.value = '';
                        confirmInput.value = '';
                        showToast('Admin passphrase updated.', 'success');
                    } catch (err) {
                        showToast(err?.message || 'Failed to change passphrase.', 'error');
                    } finally {
                        submitBtn.disabled = false;
                        submitBtn.textContent = 'Update Admin Passphrase';
                    }
                }
            }, [
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'admin-cur-pass' }, 'Current Passphrase'),
                    currentInput
                ]),
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'admin-new-pass' }, 'New Passphrase'),
                    newInput,
                    el('span', { className: 'form-hint' }, '12–128 characters; spaces are preserved.')
                ]),
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'admin-confirm-new-pass' }, 'Confirm New Passphrase'),
                    confirmInput
                ]),
                submitBtn
            ])
        ]);
    }

    function renderAuditTab() {
        const filterInput = el('input', {
            type: 'text',
            className: 'form-control',
            style: { width: '220px' },
            placeholder: 'Filter eventType (e.g. LOGIN)',
            value: state.auditEventType
        });

        async function loadLogs(newOffset) {
            state.auditOffset = Math.max(0, newOffset);
            state.auditEventType = filterInput.value.trim();
            try {
                const logs = await api.getAuditLogs({
                    limit: state.auditLimit,
                    offset: state.auditOffset,
                    eventType: state.auditEventType
                });
                state.auditLogs = Array.isArray(logs) ? logs : [];
                renderTabContent();
            } catch (err) {
                showToast(err?.message || 'Failed to load audit logs.', 'error');
            }
        }

        return el('div', { className: 'card' }, [
            el('div', { className: 'card-header' }, [
                el('h3', { className: 'card-title' }, 'Security Audit Log'),
                el('div', { className: 'toolbar-group' }, [
                    filterInput,
                    el('button', {
                        type: 'button',
                        className: 'btn btn-secondary btn-sm',
                        onClick: () => loadLogs(0)
                    }, 'Filter'),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-ghost btn-sm',
                        onClick: () => {
                            filterInput.value = '';
                            loadLogs(0);
                        }
                    }, 'Reset')
                ])
            ]),
            state.auditLogs.length === 0
                ? el('p', { className: 'page-subtitle' }, 'No audit log entries match your filter.')
                : el('div', { className: 'table-wrap' }, [
                    el('table', { className: 'data-table' }, [
                        el('thead', {}, el('tr', {}, [
                            el('th', {}, 'Time'),
                            el('th', {}, 'Event'),
                            el('th', {}, 'Outcome'),
                            el('th', {}, 'Actor'),
                            el('th', {}, 'Source IP'),
                            el('th', {}, 'Details')
                        ])),
                        el('tbody', {}, state.auditLogs.map((log) =>
                            el('tr', {}, [
                                el('td', { style: { whiteSpace: 'nowrap', fontSize: '0.82rem' } }, formatUtcTimestamp(log.timestampUtc)),
                                el('td', { style: { fontFamily: 'var(--font-mono)', fontSize: '0.82rem' } }, log.eventType),
                                el('td', {}, el('span', { className: outcomeBadgeClass(log.outcome) }, log.outcome)),
                                el('td', {}, log.actorUsername || '—'),
                                el('td', { style: { fontFamily: 'var(--font-mono)', fontSize: '0.82rem' } }, log.sourceIp || '—'),
                                el('td', {}, log.details || '—')
                            ])
                        ))
                    ])
                ]),
            el('div', { className: 'toolbar', style: { marginTop: '0.85rem', marginBottom: 0 } }, [
                el('span', { className: 'form-hint' }, `Showing ${state.auditLogs.length} entries (offset ${state.auditOffset})`),
                el('div', { className: 'toolbar-group' }, [
                    el('button', {
                        type: 'button',
                        className: 'btn btn-secondary btn-xs',
                        disabled: state.auditOffset === 0,
                        onClick: () => loadLogs(state.auditOffset - state.auditLimit)
                    }, '← Newer'),
                    el('button', {
                        type: 'button',
                        className: 'btn btn-secondary btn-xs',
                        disabled: state.auditLogs.length < state.auditLimit,
                        onClick: () => loadLogs(state.auditOffset + state.auditLimit)
                    }, 'Older →')
                ])
            ])
        ]);
    }

    const tabs = [
        { id: 'accounts', label: 'Import Account Presets' },
        { id: 'backups', label: 'SQLite Backups' },
        { id: 'security', label: 'Passphrase & Security' },
        { id: 'audit', label: 'Security Audit Log' }
    ];

    const tabBar = el('div', { className: 'tabs' });

    function renderTabButtons() {
        clearEl(tabBar);
        for (const t of tabs) {
            tabBar.appendChild(
                el('button', {
                    type: 'button',
                    className: state.activeTab === t.id ? 'tab-btn active' : 'tab-btn',
                    onClick: () => {
                        state.activeTab = t.id;
                        renderTabButtons();
                        renderTabContent();
                    }
                }, t.label)
            );
        }
    }

    function renderTabContent() {
        clearEl(bodySlot);
        if (state.activeTab === 'accounts') {
            bodySlot.appendChild(renderAccountsTab());
        } else if (state.activeTab === 'backups') {
            bodySlot.appendChild(renderBackupsTab());
        } else if (state.activeTab === 'security') {
            bodySlot.appendChild(renderSecurityTab());
        } else {
            bodySlot.appendChild(renderAuditTab());
        }
    }

    renderTabButtons();
    renderTabContent();

    clearEl(container);
    container.appendChild(
        el('div', {}, [
            el('div', { className: 'page-header' }, [
                el('div', {}, [
                    el('h1', { className: 'page-title' }, 'Admin Panel'),
                    el('p', { className: 'page-subtitle' }, 'Manage saved card presets, SQLite snapshots, Admin passphrase, and security audit logs.')
                ]),
                el('div', { className: 'page-actions' }, [
                    el('a', { href: '#/events', className: 'btn btn-secondary btn-sm' }, '← Back to Events')
                ])
            ]),
            tabBar,
            bodySlot
        ])
    );
}
