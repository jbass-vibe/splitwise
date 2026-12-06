import { api } from './api.js';
import { el, clearEl } from './formatters.js';
import { showToast } from './components/toast.js';
import { openModal, closeModal } from './components/modal.js';

export const appState = {
    auth: {
        isSetupRequired: false,
        isAdmin: false,
        role: 'Guest',
        displayName: 'Guest',
        requireHttps: false
    },
    currencies: []
};

export function getCurrencyInfo(code) {
    const normalized = (code || 'USD').trim().toUpperCase();
    const match = appState.currencies.find((c) => c.code === normalized);
    return match || { code: normalized, symbol: normalized, name: normalized, decimalPlaces: 2 };
}

export async function ensureCurrencies() {
    if (appState.currencies.length === 0) {
        try {
            appState.currencies = await api.getCurrencies();
        } catch (err) {
            showToast(err.message || 'Failed to load currencies.', 'warning');
        }
    }
    return appState.currencies;
}

export async function refreshAuth() {
    try {
        const status = await api.getAuthStatus();
        appState.auth = {
            isSetupRequired: Boolean(status.isSetupRequired),
            isAdmin: Boolean(status.isAdmin),
            role: status.role || (status.isAdmin ? 'Admin' : 'Guest'),
            displayName: status.displayName || (status.isAdmin ? 'Administrator' : 'Guest'),
            requireHttps: Boolean(status.requireHttps)
        };
    } catch (err) {
        showToast(err.message || 'Could not verify session status.', 'warning');
    }
    updateHeaderAuthUi();
    return appState.auth;
}

function updateHeaderAuthUi() {
    const rolePill = document.getElementById('role-pill');
    const authBtn = document.getElementById('auth-action-btn');
    const adminTab = document.getElementById('nav-admin-tab');

    if (rolePill) {
        if (appState.auth.isAdmin) {
            rolePill.textContent = `Admin: ${appState.auth.displayName}`;
            rolePill.className = 'role-pill role-admin';
        } else {
            rolePill.textContent = 'Guest Mode';
            rolePill.className = 'role-pill role-guest';
        }
    }

    if (authBtn) {
        if (appState.auth.isAdmin) {
            authBtn.textContent = 'Sign Out';
        } else if (appState.auth.isSetupRequired) {
            authBtn.textContent = 'Admin Setup';
        } else {
            authBtn.textContent = 'Admin Sign In';
        }
    }

    if (adminTab) {
        adminTab.classList.toggle('hidden', !appState.auth.isAdmin);
    }
}

export async function openAdminAuthModal() {
    try {
        const mod = await import('./components/adminLoginModal.js');
        if (typeof mod.openAdminLoginModal === 'function') {
            mod.openAdminLoginModal({
                appState,
                onSuccess: async () => {
                    await refreshAuth();
                    await renderCurrentRoute();
                }
            });
            return;
        }
    } catch {
        // Fallback when Wave 4b adminLoginModal.js is not yet present
    }

    openModal({
        title: appState.auth.isSetupRequired ? 'Admin Setup' : 'Admin Sign In',
        body: el('p', {}, 'Admin authentication modal (CP-12) is not yet installed in this build.'),
        footer: el('button', { type: 'button', className: 'btn btn-secondary', onClick: () => closeModal() }, 'Close')
    });
}

async function handleAuthButtonClick() {
    if (appState.auth.isAdmin) {
        try {
            await api.logoutAdmin();
            showToast('Signed out to Guest Mode.', 'info');
            await refreshAuth();
            if (window.location.hash.startsWith('#/admin') || window.location.hash.includes('/import')) {
                navigate('#/events');
            } else {
                await renderCurrentRoute();
            }
        } catch (err) {
            showToast(err.message || 'Sign out failed.', 'error');
        }
        return;
    }

    await openAdminAuthModal();
}

export function navigate(hash) {
    const normalized = hash.startsWith('#') ? hash : `#${hash}`;
    if (window.location.hash === normalized) {
        renderCurrentRoute();
    } else {
        window.location.hash = normalized;
    }
}

function parseRoute(rawHash) {
    const cleaned = (rawHash || '#/events').replace(/^#\/?/, '');
    const path = cleaned.split('?')[0].replace(/\/+$/, '');

    if (!path || path === 'events') {
        return { name: 'events', navKey: 'events', params: {} };
    }

    const importMatch = /^events\/(\d+)\/import$/.exec(path);
    if (importMatch) {
        return { name: 'csvImport', navKey: 'events', params: { eventId: Number(importMatch[1]) } };
    }

    const eventDetailMatch = /^events\/(\d+)$/.exec(path);
    if (eventDetailMatch) {
        return { name: 'eventDetail', navKey: 'events', params: { eventId: Number(eventDetailMatch[1]) } };
    }

    if (path === 'balances') {
        return { name: 'balances', navKey: 'balances', params: {} };
    }

    if (path === 'attendees') {
        return { name: 'attendees', navKey: 'attendees', params: {} };
    }

    if (path === 'admin') {
        return { name: 'admin', navKey: 'admin', params: {} };
    }

    return { name: 'notFound', navKey: '', params: { path } };
}

function updateActiveNav(navKey) {
    const tabs = document.querySelectorAll('.main-nav .nav-tab');
    for (const tab of tabs) {
        const route = tab.getAttribute('data-route');
        tab.classList.toggle('active', route === navKey);
    }
}

function renderAdminRequired(container, title) {
    clearEl(container);
    container.appendChild(
        el('div', { className: 'card empty-state' }, [
            el('h2', { className: 'page-title' }, title),
            el('p', { className: 'page-subtitle' }, 'Administrator sign-in is required to access this area.'),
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
}

function renderViewUnavailable(container, label, err) {
    clearEl(container);
    container.appendChild(
        el('div', { className: 'card empty-state' }, [
            el('h2', { className: 'page-title' }, label),
            el('p', { className: 'page-subtitle' }, 'This view module is not yet loaded.'),
            err ? el('p', { className: 'form-hint' }, err.message || String(err)) : null,
            el('div', { style: { marginTop: '1rem' } }, [
                el('a', { href: '#/events', className: 'btn btn-secondary' }, 'Go to Events')
            ])
        ])
    );
}

function renderLoading(container) {
    clearEl(container);
    container.appendChild(
        el('div', { className: 'loading-shell' }, [
            el('div', { className: 'spinner', 'aria-hidden': 'true' }),
            el('p', {}, 'Loading…')
        ])
    );
}

export async function renderCurrentRoute() {
    const main = document.getElementById('app-main');
    if (!main) {
        return;
    }

    const route = parseRoute(window.location.hash);
    updateActiveNav(route.navKey);
    renderLoading(main);

    const context = {
        appState,
        navigate,
        refreshAuth,
        openAdminAuthModal,
        getCurrencyInfo
    };

    try {
        if (route.name === 'events') {
            const mod = await import('./views/eventsView.js');
            await mod.renderEventsView(main, context);
            return;
        }

        if (route.name === 'eventDetail') {
            const mod = await import('./views/eventDetailView.js');
            await mod.renderEventDetailView(main, { ...context, eventId: route.params.eventId });
            return;
        }

        if (route.name === 'csvImport') {
            if (!appState.auth.isAdmin) {
                renderAdminRequired(main, 'Admin CSV Import');
                return;
            }
            const mod = await import('./views/csvImportView.js');
            await mod.renderCsvImportView(main, { ...context, eventId: route.params.eventId });
            return;
        }

        if (route.name === 'balances') {
            const mod = await import('./views/globalBalancesView.js');
            await mod.renderGlobalBalancesView(main, context);
            return;
        }

        if (route.name === 'attendees') {
            const mod = await import('./views/attendeesView.js');
            await mod.renderAttendeesView(main, context);
            return;
        }

        if (route.name === 'admin') {
            if (!appState.auth.isAdmin) {
                renderAdminRequired(main, 'Admin Panel');
                return;
            }
            const mod = await import('./views/adminView.js');
            await mod.renderAdminView(main, context);
            return;
        }

        clearEl(main);
        main.appendChild(
            el('div', { className: 'card empty-state' }, [
                el('h2', { className: 'page-title' }, 'Page Not Found'),
                el('p', { className: 'page-subtitle' }, `Unknown route: #/${route.params.path || ''}`),
                el('div', { style: { marginTop: '1rem' } }, [
                    el('a', { href: '#/events', className: 'btn btn-primary' }, 'Back to Events')
                ])
            ])
        );
    } catch (err) {
        renderViewUnavailable(main, 'View Unavailable', err);
    }
}

async function initApp() {
    const authBtn = document.getElementById('auth-action-btn');
    if (authBtn) {
        authBtn.addEventListener('click', handleAuthButtonClick);
    }

    window.addEventListener('hashchange', () => {
        renderCurrentRoute();
    });

    await Promise.all([refreshAuth(), ensureCurrencies()]);

    if (!window.location.hash || window.location.hash === '#') {
        window.location.replace('#/events');
    } else {
        await renderCurrentRoute();
    }
}

if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', initApp);
} else {
    initApp();
}
