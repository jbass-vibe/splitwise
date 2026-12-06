import { el, clearEl } from '../formatters.js';

const TOAST_ICONS = {
    success: '✓',
    error: '✕',
    warning: '⚠',
    info: 'ℹ'
};

export function showToast(message, type = 'info', durationMs = 3800) {
    const root = document.getElementById('toast-root');
    if (!root) {
        return;
    }

    const safeType = ['success', 'error', 'warning', 'info'].includes(type) ? type : 'info';
    const icon = TOAST_ICONS[safeType];

    const dismissBtn = el('button', {
        type: 'button',
        className: 'toast-dismiss',
        'aria-label': 'Dismiss notification',
        onClick: () => removeToast()
    }, '×');

    const toastEl = el('div', {
        className: `toast toast-${safeType}`,
        role: safeType === 'error' ? 'alert' : 'status'
    }, [
        el('span', {}, `${icon} ${message}`),
        dismissBtn
    ]);

    let removed = false;
    let timerId = null;

    function removeToast() {
        if (removed) {
            return;
        }
        removed = true;
        if (timerId !== null) {
            clearTimeout(timerId);
        }
        if (toastEl.parentNode) {
            toastEl.parentNode.removeChild(toastEl);
        }
    }

    root.appendChild(toastEl);
    if (durationMs > 0) {
        timerId = setTimeout(removeToast, durationMs);
    }

    return removeToast;
}

export function clearToasts() {
    const root = document.getElementById('toast-root');
    if (root) {
        clearEl(root);
    }
}
