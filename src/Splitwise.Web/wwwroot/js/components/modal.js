import { el, clearEl } from '../formatters.js';

let activeModalState = null;

export function closeModal() {
    if (!activeModalState) {
        return;
    }

    const { root, keyHandler, prevFocus, onClose } = activeModalState;
    activeModalState = null;

    document.removeEventListener('keydown', keyHandler);
    clearEl(root);

    if (prevFocus && typeof prevFocus.focus === 'function' && document.contains(prevFocus)) {
        prevFocus.focus();
    }

    if (typeof onClose === 'function') {
        onClose();
    }
}

export function openModal({ title, body, footer = null, onClose = null, wide = false } = {}) {
    const root = document.getElementById('modal-root');
    if (!root) {
        return null;
    }

    if (activeModalState) {
        closeModal();
    }

    const prevFocus = document.activeElement;

    const closeBtn = el('button', {
        type: 'button',
        className: 'modal-close',
        'aria-label': 'Close dialog',
        onClick: () => closeModal()
    }, '×');

    const titleId = 'modal-dialog-title';
    const headerEl = el('div', { className: 'modal-header' }, [
        el('h2', { className: 'modal-title', id: titleId }, title || ''),
        closeBtn
    ]);

    const bodyContent = body instanceof Node
        ? body
        : el('div', {}, body ? String(body) : '');
    const bodyEl = el('div', { className: 'modal-body' }, bodyContent);

    const dialogChildren = [headerEl, bodyEl];

    if (footer) {
        const footerContent = Array.isArray(footer) ? footer : [footer];
        dialogChildren.push(el('div', { className: 'modal-footer' }, footerContent));
    }

    const dialogEl = el('div', {
        className: wide ? 'modal-dialog modal-wide' : 'modal-dialog',
        role: 'dialog',
        'aria-modal': 'true',
        'aria-labelledby': titleId
    }, dialogChildren);

    const backdropEl = el('div', {
        className: 'modal-backdrop',
        onClick: (e) => {
            if (e.target === backdropEl) {
                closeModal();
            }
        }
    }, dialogEl);

    const keyHandler = (e) => {
        if (e.key === 'Escape') {
            e.preventDefault();
            closeModal();
        }
    };

    document.addEventListener('keydown', keyHandler);
    clearEl(root);
    root.appendChild(backdropEl);

    activeModalState = { root, keyHandler, prevFocus, onClose };

    const firstFocusable = dialogEl.querySelector('input, select, textarea, button:not(.modal-close)');
    if (firstFocusable && typeof firstFocusable.focus === 'function') {
        firstFocusable.focus();
    } else {
        closeBtn.focus();
    }

    return {
        close: closeModal,
        dialog: dialogEl,
        body: bodyEl
    };
}
