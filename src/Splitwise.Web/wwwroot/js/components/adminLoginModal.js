import { api } from '../api.js';
import { el, clearEl } from '../formatters.js';
import { openModal, closeModal } from './modal.js';
import { showToast } from './toast.js';

export function openAdminLoginModal({ appState, onSuccess } = {}) {
    const isSetup = Boolean(appState?.auth?.isSetupRequired);
    let busy = false;

    const errorBanner = el('div', { className: 'banner banner-danger hidden', role: 'alert' });

    function setError(message) {
        if (!message) {
            errorBanner.classList.add('hidden');
            clearEl(errorBanner);
            return;
        }
        clearEl(errorBanner);
        errorBanner.appendChild(el('span', {}, message));
        errorBanner.classList.remove('hidden');
    }

    if (isSetup) {
        const setupTokenInput = el('input', {
            type: 'text',
            id: 'admin-setup-token',
            className: 'form-control',
            placeholder: 'Paste token from setup-token.txt',
            autocomplete: 'off',
            required: true
        });
        const usernameInput = el('input', {
            type: 'text',
            id: 'admin-setup-username',
            className: 'form-control',
            value: 'admin',
            autocomplete: 'username',
            required: true
        });
        const displayNameInput = el('input', {
            type: 'text',
            id: 'admin-setup-displayname',
            className: 'form-control',
            value: 'Administrator'
        });
        const passwordInput = el('input', {
            type: 'password',
            id: 'admin-setup-password',
            className: 'form-control',
            placeholder: '12–128 characters (spaces allowed)',
            autocomplete: 'new-password',
            required: true
        });
        const confirmInput = el('input', {
            type: 'password',
            id: 'admin-setup-confirm',
            className: 'form-control',
            placeholder: 'Re-enter passphrase',
            autocomplete: 'new-password',
            required: true
        });
        const rememberCheckbox = el('input', {
            type: 'checkbox',
            id: 'admin-setup-remember',
            checked: true
        });

        const submitBtn = el('button', {
            type: 'submit',
            className: 'btn btn-primary'
        }, 'Complete Setup & Sign In');

        const cancelBtn = el('button', {
            type: 'button',
            className: 'btn btn-secondary',
            onClick: () => closeModal()
        }, 'Cancel');

        const form = el('form', {
            id: 'admin-setup-form',
            onSubmit: async (e) => {
                e.preventDefault();
                if (busy) {
                    return;
                }
                setError('');

                const setupToken = setupTokenInput.value.trim();
                const username = usernameInput.value.trim();
                const displayName = displayNameInput.value.trim() || 'Administrator';
                const password = passwordInput.value;
                const confirm = confirmInput.value;
                const rememberMe = Boolean(rememberCheckbox.checked);

                if (!setupToken) {
                    setError('Setup token from setup-token.txt is required.');
                    return;
                }
                if (!username) {
                    setError('Username is required.');
                    return;
                }
                if (password.length < 12 || password.length > 128) {
                    setError('Passphrase must be between 12 and 128 characters.');
                    return;
                }
                if (password !== confirm) {
                    setError('Passphrases do not match.');
                    return;
                }

                busy = true;
                submitBtn.disabled = true;
                submitBtn.textContent = 'Setting up…';

                try {
                    await api.setupAdmin({
                        setupToken,
                        username,
                        password,
                        displayName
                    });

                    await api.loginAdmin({
                        username,
                        password,
                        rememberMe
                    });

                    showToast('Admin account initialized and signed in.', 'success');
                    closeModal();
                    if (typeof onSuccess === 'function') {
                        await onSuccess();
                    }
                } catch (err) {
                    setError(err?.message || 'Admin setup failed.');
                } finally {
                    busy = false;
                    submitBtn.disabled = false;
                    submitBtn.textContent = 'Complete Setup & Sign In';
                }
            }
        }, [
            el('div', { className: 'banner banner-info' }, [
                el('span', {}, 'First-run setup: enter the one-time token from '),
                el('code', {}, 'setup-token.txt'),
                el('span', {}, ' on the host machine to create the Administrator passphrase.')
            ]),
            errorBanner,
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'admin-setup-token' }, 'Host Setup Token'),
                setupTokenInput
            ]),
            el('div', { className: 'form-row' }, [
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'admin-setup-username' }, 'Admin Username'),
                    usernameInput
                ]),
                el('div', { className: 'form-group' }, [
                    el('label', { className: 'form-label', for: 'admin-setup-displayname' }, 'Display Name'),
                    displayNameInput
                ])
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'admin-setup-password' }, 'Admin Passphrase'),
                passwordInput,
                el('span', { className: 'form-hint' }, '12–128 characters. Passphrases with spaces are supported.')
            ]),
            el('div', { className: 'form-group' }, [
                el('label', { className: 'form-label', for: 'admin-setup-confirm' }, 'Confirm Passphrase'),
                confirmInput
            ]),
            el('label', { className: 'form-check' }, [
                rememberCheckbox,
                el('span', {}, 'Remember me on this device')
            ])
        ]);

        openModal({
            title: 'First-Run Admin Setup',
            body: form,
            footer: [
                cancelBtn,
                el('button', {
                    type: 'button',
                    className: 'btn btn-primary',
                    onClick: () => form.requestSubmit()
                }, 'Complete Setup & Sign In')
            ]
        });
        return;
    }

    // Normal Admin Sign-In Mode
    const usernameInput = el('input', {
        type: 'text',
        id: 'admin-login-username',
        className: 'form-control',
        value: 'admin',
        autocomplete: 'username',
        required: true
    });
    const passwordInput = el('input', {
        type: 'password',
        id: 'admin-login-password',
        className: 'form-control',
        placeholder: 'Enter admin passphrase',
        autocomplete: 'current-password',
        required: true
    });
    const rememberCheckbox = el('input', {
        type: 'checkbox',
        id: 'admin-login-remember',
        checked: true
    });

    const footerSubmitBtn = el('button', {
        type: 'button',
        className: 'btn btn-primary',
        onClick: () => form.requestSubmit()
    }, 'Sign In');

    const form = el('form', {
        id: 'admin-login-form',
        onSubmit: async (e) => {
            e.preventDefault();
            if (busy) {
                return;
            }
            setError('');

            const username = usernameInput.value.trim();
            const password = passwordInput.value;
            const rememberMe = Boolean(rememberCheckbox.checked);

            if (!username || !password) {
                setError('Username and passphrase are required.');
                return;
            }

            busy = true;
            footerSubmitBtn.disabled = true;
            footerSubmitBtn.textContent = 'Signing in…';

            try {
                await api.loginAdmin({ username, password, rememberMe });
                showToast('Signed in as Admin.', 'success');
                closeModal();
                if (typeof onSuccess === 'function') {
                    await onSuccess();
                }
            } catch (err) {
                setError(err?.message || 'Sign in failed.');
            } finally {
                busy = false;
                footerSubmitBtn.disabled = false;
                footerSubmitBtn.textContent = 'Sign In';
            }
        }
    }, [
        el('p', { className: 'page-subtitle', style: { marginBottom: '0.85rem' } },
            'Guests can already view visible events, add expenses, and record settlements. Sign in as Admin to manage hidden events, CSV imports, backups, and security.'),
        errorBanner,
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label', for: 'admin-login-username' }, 'Username'),
            usernameInput
        ]),
        el('div', { className: 'form-group' }, [
            el('label', { className: 'form-label', for: 'admin-login-password' }, 'Passphrase'),
            passwordInput
        ]),
        el('label', { className: 'form-check' }, [
            rememberCheckbox,
            el('span', {}, 'Remember me on this device')
        ])
    ]);

    openModal({
        title: 'Admin Sign In',
        body: form,
        footer: [
            el('button', {
                type: 'button',
                className: 'btn btn-secondary',
                onClick: () => closeModal()
            }, 'Cancel'),
            footerSubmitBtn
        ]
    });

    // Focus passphrase directly since username defaults to 'admin'
    setTimeout(() => {
        passwordInput.focus();
    }, 0);
}
