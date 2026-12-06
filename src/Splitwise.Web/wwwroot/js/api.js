// Offline API client wrapping fetch with X-Splitwise-Request CSRF header and consistent error handling

export class ApiError extends Error {
    constructor(message, status, data = null) {
        super(message);
        this.name = 'ApiError';
        this.status = status;
        this.data = data;
    }
}

let cachedCurrencies = null;

function buildQuery(params = {}) {
    const qs = new URLSearchParams();
    for (const [key, val] of Object.entries(params)) {
        if (val !== undefined && val !== null && val !== '') {
            qs.set(key, String(val));
        }
    }
    const str = qs.toString();
    return str ? `?${str}` : '';
}

async function parseErrorResponse(res) {
    let data = null;
    let message = `Request failed (${res.status})`;
    const contentType = res.headers.get('content-type') || '';

    try {
        if (contentType.includes('application/json')) {
            data = await res.json();
            message = data?.error || data?.title || data?.detail || message;
        } else {
            const text = await res.text();
            if (text && text.trim().length > 0) {
                message = text.trim();
            }
        }
    } catch {
        // Ignore parse failures and keep fallback status message
    }

    return new ApiError(message, res.status, data);
}

export async function request(url, options = {}) {
    const method = (options.method || 'GET').toUpperCase();
    const headers = new Headers(options.headers || {});
    headers.set('X-Splitwise-Request', '1');

    let body = options.body;
    const isFormData = typeof FormData !== 'undefined' && body instanceof FormData;

    if (body !== undefined && body !== null && !isFormData && typeof body !== 'string') {
        if (!headers.has('Content-Type')) {
            headers.set('Content-Type', 'application/json');
        }
        body = JSON.stringify(body);
    }

    const res = await fetch(url, {
        method,
        headers,
        body,
        credentials: 'same-origin'
    });

    if (!res.ok) {
        throw await parseErrorResponse(res);
    }

    if (res.status === 204) {
        return null;
    }

    if (options.responseType === 'text') {
        return res.text();
    }

    const contentType = res.headers.get('content-type') || '';
    if (contentType.includes('application/json')) {
        return res.json();
    }
    return res.text();
}

export const api = {
    // --- Auth ---
    getAuthStatus() {
        return request('/api/auth/status');
    },
    setupAdmin(payload) {
        return request('/api/auth/setup', { method: 'POST', body: payload });
    },
    loginAdmin(payload) {
        return request('/api/auth/login', { method: 'POST', body: payload });
    },
    logoutAdmin() {
        return request('/api/auth/logout', { method: 'POST', body: {} });
    },
    changeAdminPassword(payload) {
        return request('/api/auth/change-password', { method: 'POST', body: payload });
    },

    // --- Currencies ---
    async getCurrencies(forceRefresh = false) {
        if (cachedCurrencies && !forceRefresh) {
            return cachedCurrencies;
        }
        cachedCurrencies = await request('/api/currencies');
        return cachedCurrencies;
    },

    // --- Attendees ---
    getAttendees(includeArchived = false) {
        const query = includeArchived ? '?includeArchived=true' : '';
        return request(`/api/attendees${query}`);
    },
    createAttendee(payload) {
        return request('/api/attendees', { method: 'POST', body: payload });
    },
    updateAttendee(id, payload) {
        return request(`/api/attendees/${id}`, { method: 'PUT', body: payload });
    },
    setAttendeeArchived(id, isArchived = true) {
        return request(`/api/attendees/${id}/archive`, { method: 'POST', body: { isArchived } });
    },
    deleteAttendee(id) {
        return request(`/api/attendees/${id}`, { method: 'DELETE' });
    },

    // --- Events ---
    getEvents() {
        return request('/api/events');
    },
    createEvent(payload) {
        return request('/api/events', { method: 'POST', body: payload });
    },
    getEvent(id) {
        return request(`/api/events/${id}`);
    },
    updateEvent(id, payload) {
        return request(`/api/events/${id}`, { method: 'PUT', body: payload });
    },
    setEventVisibility(id, isGuestVisible) {
        return request(`/api/events/${id}/visibility`, {
            method: 'PATCH',
            body: { isGuestVisible }
        });
    },
    deleteEvent(id) {
        return request(`/api/events/${id}`, { method: 'DELETE' });
    },
    addEventAttendee(eventId, payload) {
        return request(`/api/events/${eventId}/attendees`, { method: 'POST', body: payload });
    },
    updateEventAttendeeDefault(eventId, attendeeId, isDefaultParticipant) {
        return request(`/api/events/${eventId}/attendees/${attendeeId}`, {
            method: 'PATCH',
            body: { isDefaultParticipant }
        });
    },
    removeEventAttendee(eventId, attendeeId) {
        return request(`/api/events/${eventId}/attendees/${attendeeId}`, { method: 'DELETE' });
    },

    // --- Expenses & Exchange Rates ---
    getEventExpenses(eventId, filters = {}) {
        const query = buildQuery({
            payerAttendeeId: filters.payerAttendeeId,
            participantAttendeeId: filters.participantAttendeeId,
            category: filters.category,
            search: filters.search,
            startDate: filters.startDate,
            endDate: filters.endDate,
            sourceAccount: filters.sourceAccount
        });
        return request(`/api/events/${eventId}/expenses${query}`);
    },
    createExpense(eventId, payload) {
        return request(`/api/events/${eventId}/expenses`, { method: 'POST', body: payload });
    },
    updateExpense(eventId, expenseId, payload) {
        return request(`/api/events/${eventId}/expenses/${expenseId}`, { method: 'PUT', body: payload });
    },
    deleteExpense(eventId, expenseId, tombstoneScope = 'none') {
        const query = buildQuery({ tombstoneScope });
        return request(`/api/events/${eventId}/expenses/${expenseId}${query}`, { method: 'DELETE' });
    },
    bulkUpdateExpenses(eventId, payload) {
        return request(`/api/events/${eventId}/expenses/bulk-update`, {
            method: 'POST',
            body: payload
        });
    },
    bulkDeleteExpenses(eventId, payload) {
        return request(`/api/events/${eventId}/expenses/bulk-delete`, {
            method: 'POST',
            body: payload
        });
    },
    getEventExchangeRates(eventId) {
        return request(`/api/events/${eventId}/exchange-rates`);
    },
    applyEventExchangeRate(eventId, payload) {
        return request(`/api/events/${eventId}/exchange-rates/apply`, { method: 'POST', body: payload });
    },

    // --- Balances, Summaries, CSV Export & Settlements ---
    getEventBalances(eventId) {
        return request(`/api/events/${eventId}/balances`);
    },
    getEventSummaryText(eventId) {
        return request(`/api/events/${eventId}/summary-text`, { responseType: 'text' });
    },
    getEventExportCsvUrl(eventId) {
        return `/api/events/${eventId}/export-csv`;
    },
    getEventSettlements(eventId) {
        return request(`/api/events/${eventId}/settlements`);
    },
    createEventSettlement(eventId, payload) {
        return request(`/api/events/${eventId}/settlements`, { method: 'POST', body: payload });
    },
    updateSettlement(settlementId, payload) {
        return request(`/api/settlements/${settlementId}`, { method: 'PUT', body: payload });
    },
    deleteSettlement(settlementId) {
        return request(`/api/settlements/${settlementId}`, { method: 'DELETE' });
    },
    getGlobalBalances() {
        return request('/api/balances/global');
    },
    getGlobalSummaryText() {
        return request('/api/balances/global/summary-text', { responseType: 'text' });
    },
    getGlobalSettlements() {
        return request('/api/settlements/global');
    },
    createGlobalSettlement(payload) {
        return request('/api/settlements/global', { method: 'POST', body: payload });
    },

    // --- Admin CSV Import & Import Accounts ---
    getImportAccounts() {
        return request('/api/admin/import-accounts');
    },
    createImportAccount(payload) {
        return request('/api/admin/import-accounts', { method: 'POST', body: payload });
    },
    deleteImportAccount(id) {
        return request(`/api/admin/import-accounts/${id}`, { method: 'DELETE' });
    },
    stageEventCsv(eventId, formData) {
        return request(`/api/events/${eventId}/csv/stage`, { method: 'POST', body: formData });
    },
    getStagingSession(eventId, stagingSessionId) {
        return request(`/api/events/${eventId}/csv/staging/${encodeURIComponent(stagingSessionId)}`);
    },
    commitStagingSession(eventId, stagingSessionId, payload) {
        return request(`/api/events/${eventId}/csv/staging/${encodeURIComponent(stagingSessionId)}/commit`, {
            method: 'POST',
            body: payload
        });
    },

    // --- Admin Backups & Audit Logs ---
    getBackups() {
        return request('/api/admin/backups');
    },
    createBackup() {
        return request('/api/admin/backups', { method: 'POST', body: {} });
    },
    restoreBackup(fileName, adminPassword) {
        return request(`/api/admin/backups/restore/${encodeURIComponent(fileName)}`, {
            method: 'POST',
            body: { adminPassword }
        });
    },
    getAuditLogs({ limit = 100, offset = 0, eventType = '' } = {}) {
        const query = buildQuery({ limit, offset, eventType });
        return request(`/api/admin/audit-logs${query}`);
    }
};
