// Integer minor-unit currency formatting, date formatting, and XSS-safe DOM helpers

const DEFAULT_CURRENCY_META = Object.freeze({
    USD: { symbol: '$', decimalPlaces: 2 },
    EUR: { symbol: '€', decimalPlaces: 2 },
    GBP: { symbol: '£', decimalPlaces: 2 },
    JPY: { symbol: '¥', decimalPlaces: 0 },
    CAD: { symbol: 'CA$', decimalPlaces: 2 },
    MXN: { symbol: 'MX$', decimalPlaces: 2 },
    CHF: { symbol: 'CHF', decimalPlaces: 2 },
    AUD: { symbol: 'A$', decimalPlaces: 2 },
    NZD: { symbol: 'NZ$', decimalPlaces: 2 },
    KRW: { symbol: '₩', decimalPlaces: 0 },
    TWD: { symbol: 'NT$', decimalPlaces: 2 },
    THB: { symbol: '฿', decimalPlaces: 2 },
    SGD: { symbol: 'S$', decimalPlaces: 2 },
    HKD: { symbol: 'HK$', decimalPlaces: 2 },
    INR: { symbol: '₹', decimalPlaces: 2 },
    BRL: { symbol: 'R$', decimalPlaces: 2 },
    SEK: { symbol: 'kr', decimalPlaces: 2 },
    NOK: { symbol: 'kr', decimalPlaces: 2 },
    DKK: { symbol: 'kr', decimalPlaces: 2 },
    ISK: { symbol: 'kr', decimalPlaces: 0 },
    CZK: { symbol: 'Kč', decimalPlaces: 2 },
    PLN: { symbol: 'zł', decimalPlaces: 2 },
    ZAR: { symbol: 'R', decimalPlaces: 2 },
    TRY: { symbol: '₺', decimalPlaces: 2 },
    AED: { symbol: 'د.إ', decimalPlaces: 2 },
    VND: { symbol: '₫', decimalPlaces: 0 },
    CLP: { symbol: '$', decimalPlaces: 0 }
});

function resolveCurrencyMeta(currencyCode, currencies = null) {
    const code = (currencyCode || 'USD').trim().toUpperCase();
    if (Array.isArray(currencies)) {
        const found = currencies.find((c) => c.code === code);
        if (found) {
            return { code: found.code, symbol: found.symbol || code, decimalPlaces: Number(found.decimalPlaces ?? 2) };
        }
    }
    const fallback = DEFAULT_CURRENCY_META[code];
    if (fallback) {
        return { code, symbol: fallback.symbol, decimalPlaces: fallback.decimalPlaces };
    }
    return { code, symbol: code, decimalPlaces: 2 };
}

export function getDecimalPlaces(currencyCode = 'USD', currencies = null) {
    return resolveCurrencyMeta(currencyCode, currencies).decimalPlaces;
}

export function getCurrencySymbol(currencyCode = 'USD', currencies = null) {
    return resolveCurrencyMeta(currencyCode, currencies).symbol;
}

export function toMinorUnits(majorAmount, currencyCode = 'USD', currencies = null) {
    const num = Number(majorAmount);
    if (!Number.isFinite(num)) {
        return 0;
    }
    const decimals = getDecimalPlaces(currencyCode, currencies);
    const factor = 10 ** decimals;
    return Math.round(num * factor);
}

export function fromMinorUnits(minorUnits, currencyCode = 'USD', currencies = null) {
    const num = Number(minorUnits);
    if (!Number.isFinite(num)) {
        return 0;
    }
    const decimals = getDecimalPlaces(currencyCode, currencies);
    const factor = 10 ** decimals;
    return num / factor;
}

export function formatMinor(minorUnits, currencyCode = 'USD', currencies = null) {
    if (minorUnits === null || minorUnits === undefined || Number.isNaN(Number(minorUnits))) {
        return '—';
    }
    const meta = resolveCurrencyMeta(currencyCode, currencies);
    const intMinor = Math.trunc(Number(minorUnits));
    const sign = intMinor < 0 ? '-' : '';
    const absMajor = Math.abs(intMinor) / (10 ** meta.decimalPlaces);
    const formattedNumber = absMajor.toLocaleString('en-US', {
        minimumFractionDigits: meta.decimalPlaces,
        maximumFractionDigits: meta.decimalPlaces
    });

    if (meta.symbol.length > 1 && !meta.symbol.endsWith('$')) {
        return `${sign}${formattedNumber} ${meta.code}`;
    }
    return `${sign}${meta.symbol}${formattedNumber}`;
}

export function formatUsdCents(usdCents) {
    return formatMinor(usdCents, 'USD');
}

export function formatDate(isoDate) {
    if (!isoDate || typeof isoDate !== 'string') {
        return '—';
    }
    const datePart = isoDate.slice(0, 10);
    const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(datePart);
    if (!match) {
        return isoDate;
    }
    const year = Number(match[1]);
    const month = Number(match[2]) - 1;
    const day = Number(match[3]);
    const dt = new Date(Date.UTC(year, month, day));
    return dt.toLocaleDateString('en-US', {
        timeZone: 'UTC',
        month: 'short',
        day: 'numeric',
        year: 'numeric'
    });
}

export function formatDateRange(startDate, endDate) {
    if (!startDate && !endDate) {
        return 'No dates set';
    }
    if (startDate && endDate) {
        return `${formatDate(startDate)} – ${formatDate(endDate)}`;
    }
    return startDate ? `From ${formatDate(startDate)}` : `Until ${formatDate(endDate)}`;
}

export function getInitials(name) {
    if (!name || typeof name !== 'string') {
        return '?';
    }
    const parts = name.trim().split(/\s+/).filter(Boolean);
    if (parts.length === 0) {
        return '?';
    }
    if (parts.length === 1) {
        return parts[0].slice(0, 2).toUpperCase();
    }
    return (parts[0][0] + parts[parts.length - 1][0]).toUpperCase();
}

export function escapeHtml(str) {
    if (str === null || str === undefined) {
        return '';
    }
    return String(str)
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');
}

export function clearEl(node) {
    if (!node) {
        return;
    }
    while (node.firstChild) {
        node.removeChild(node.firstChild);
    }
}

export function el(tag, attrs = {}, children = []) {
    const node = document.createElement(tag);

    if (attrs && typeof attrs === 'object') {
        for (const [key, value] of Object.entries(attrs)) {
            if (value === null || value === undefined || value === false) {
                continue;
            }
            if (key === 'className' || key === 'class') {
                node.className = String(value);
            } else if (key === 'dataset' && typeof value === 'object') {
                for (const [dKey, dVal] of Object.entries(value)) {
                    if (dVal !== null && dVal !== undefined) {
                        node.dataset[dKey] = String(dVal);
                    }
                }
            } else if (key === 'style') {
                if (typeof value === 'string') {
                    node.setAttribute('style', value);
                } else if (typeof value === 'object') {
                    Object.assign(node.style, value);
                }
            } else if (key.startsWith('on') && typeof value === 'function') {
                const eventName = key.slice(2).toLowerCase();
                node.addEventListener(eventName, value);
            } else if (key === 'checked' || key === 'disabled' || key === 'selected' || key === 'readOnly' || key === 'required' || key === 'multiple') {
                node[key] = Boolean(value);
            } else if (key === 'value') {
                node.value = String(value);
            } else if (key === 'textContent') {
                node.textContent = String(value);
            } else if (value === true) {
                node.setAttribute(key, '');
            } else {
                node.setAttribute(key, String(value));
            }
        }
    }

    const list = Array.isArray(children) ? children : [children];
    for (const child of list) {
        if (child === null || child === undefined || child === false) {
            continue;
        }
        if (child instanceof Node) {
            node.appendChild(child);
        } else {
            node.appendChild(document.createTextNode(String(child)));
        }
    }

    return node;
}
