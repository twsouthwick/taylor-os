// Composes The Today Paper on one US Legal sheet. The hidden source composition is cloned into the sheet, which is
// laid out at its final print size and fonts. While a column overflows, the lowest-priority optional matter in that
// column is removed (feed stories, then Needs you items, then calendar names and locations); only when none is left is
// the lowest-priority full message replaced by its labeled summary. A full message taller than a whole column can never
// print in full, so it is shortened first.
// Nothing is clipped, scaled or split: if required content still overflows, the result explains why.

const generations = new WeakMap();
const PX_PER_INCH = 96;
const stylesheet = new URL('./today-paper.css', import.meta.url).href;

export async function fit(host) {
    const generation = (generations.get(host) ?? 0) + 1;
    generations.set(host, generation);
    await loadStyles();
    if (document.fonts) {
        await document.fonts.ready;
    }
    if (generations.get(host) !== generation || !host.isConnected) {
        return null;
    }

    const source = host.querySelector('.paper-print-source > .print-page');
    const sheet = host.querySelector('.paper-print-sheet');
    if (!source || !sheet) {
        return null;
    }

    const page = source.cloneNode(true);
    const reason = host.querySelector('[data-fit-reason]');
    sheet.removeAttribute('data-fit');
    sheet.replaceChildren(page);
    const result = compose(page);
    sheet.dataset.fit = result.state;
    if (reason) {
        reason.textContent = result.reason ?? '';
    }
    return result;
}

export function compose(page) {
    const dropped = [];
    const details = [];
    const summarized = [];
    const arrange = arranger(page);
    for (;;) {
        writeNote(page, dropped.length, details.length, summarized.length);
        const over = arrange();
        if (over.length === 0) {
            return { state: 'fits', dropped, details, summarized, reason: null };
        }

        // A full message taller than a whole column can never print in full, so it is shortened before anything else goes.
        const oversized = tooTall(over);
        if (oversized) {
            summarize(oversized, summarized);
            continue;
        }

        const drop = lowest(over, '[data-fit-drop]', 'fitDrop');
        if (drop) {
            const section = drop.closest('[data-fit-section]');
            drop.remove();
            if (drop.hasAttribute('data-fit-detail')) {
                details.push(drop.dataset.fitId);
            } else {
                dropped.push(drop.dataset.fitId);
                if (section) {
                    markOmitted(section);
                }
            }
            continue;
        }

        // In a reflowing layout, an optional story placed under the other column still takes space a full message
        // could move into, so it goes before any full message is shortened.
        const movable = lowest([...page.querySelectorAll('[data-fit-move]')], '[data-fit-drop]', 'fitDrop');
        if (movable) {
            const section = movable.closest('[data-fit-section]');
            movable.remove();
            dropped.push(movable.dataset.fitId);
            if (section) {
                markOmitted(section);
            }
            continue;
        }

        const full = lowest(over, '[data-fit-summary]:not([data-fit-summarized])', 'fitSummary');
        if (full) {
            summarize(full, summarized);
            continue;
        }

        return { state: 'overflow', dropped, details, summarized, reason: explain(page, over) };
    }
}

// The sheet's print styles, including the Legal @page size, apply only while the edition is open.
export function release() {
    for (const link of document.querySelectorAll('link[data-today-paper]')) {
        link.remove();
    }
}

function loadStyles() {
    let link = [...document.querySelectorAll('link[rel="stylesheet"]')].find(candidate => candidate.href === stylesheet);
    if (!link) {
        link = document.createElement('link');
        link.rel = 'stylesheet';
        link.href = stylesheet;
        link.dataset.todayPaper = '';
        document.head.append(link);
    }
    if (link.sheet) {
        return Promise.resolve();
    }
    // Without the print styles nothing can be measured, so a failed load fails the fit and printing stays disabled.
    return new Promise((resolve, reject) => {
        link.addEventListener('load', resolve, { once: true });
        link.addEventListener('error', () => {
            if (link.hasAttribute('data-today-paper')) {
                link.remove();
            }
            reject(new Error('The Today Paper print styles could not be loaded.'));
        }, { once: true });
    });
}

export function printSheet() {
    window.print();
}

export function reveal(id) {
    const target = document.getElementById(id);
    if (!target) {
        return;
    }
    if (!target.hasAttribute('tabindex')) {
        target.setAttribute('tabindex', '-1');
    }
    target.scrollIntoView({ block: 'start' });
    target.focus({ preventScroll: true });
}

// Sub-pixel measurement: scrollHeight rounds, which could hide a fraction of a line at the bottom of a column.
function excess(container) {
    const box = container.getBoundingClientRect();
    const limit = box.bottom - parseFloat(getComputedStyle(container).paddingBottom || '0');
    let bottom = box.top;
    for (const child of container.children) {
        const rect = child.getBoundingClientRect();
        if (rect.width > 0 || rect.height > 0) {
            bottom = Math.max(bottom, rect.bottom + parseFloat(getComputedStyle(child).marginBottom || '0'));
        }
    }
    return Math.max(bottom - limit, container.scrollWidth - container.clientWidth);
}

// Movable sections may go under any column. Each step tries every placement, keeping their order, and uses the first
// that fits, or else the one that overflows least, so space is reflowed before anything is removed.
function arranger(page) {
    const slots = [...page.querySelectorAll('[data-fit-slot]')];
    const movable = [...page.querySelectorAll('[data-fit-move]')];
    if (slots.length < 2 || movable.length === 0) {
        return () => overflowing(page);
    }
    const original = movable.map(section => slots.indexOf(section.closest('[data-fit-slot]')));
    const place = assignment => {
        movable.forEach((section, index) => slots[assignment[index]].append(section));
    };
    const assignments = [original];
    for (let code = 0; code < slots.length ** movable.length; code++) {
        const assignment = movable.map((_, index) => Math.floor(code / slots.length ** index) % slots.length);
        if (assignment.some((slot, index) => slot !== original[index])) {
            assignments.push(assignment);
        }
    }
    return () => {
        let best = null;
        for (const assignment of assignments) {
            place(assignment);
            const over = overflowing(page);
            if (over.length === 0) {
                return over;
            }
            const total = over.reduce((sum, column) => sum + excess(column), 0);
            if (!best || total < best.total) {
                best = { assignment, total };
            }
        }
        place(best.assignment);
        return overflowing(page);
    };
}

function overflowing(page) {
    const columns = [...page.querySelectorAll('.print-column')];
    const over = columns.filter(column => excess(column) > 0.5);
    if (over.length === 0 && excess(page) > 0.5) {
        return [page];
    }
    return over;
}

function lowest(containers, selector, key) {
    let found = null;
    for (const container of containers) {
        for (const candidate of container.querySelectorAll(selector)) {
            if (!found || Number(candidate.dataset[key]) > Number(found.dataset[key])) {
                found = candidate;
            }
        }
    }
    return found;
}

function summarize(block, summarized) {
    block.querySelector('.print-variant-full')?.remove();
    block.querySelector('.print-variant-summary')?.removeAttribute('hidden');
    block.dataset.fitSummarized = '';
    summarized.push(block.dataset.fitId);
}

function tooTall(containers) {
    for (const container of containers) {
        if (!container.classList.contains('print-column')) {
            continue;
        }
        for (const block of container.querySelectorAll('[data-fit-summary]:not([data-fit-summarized])')) {
            const height = [...block.getClientRects()].reduce((total, rect) => total + rect.height, 0);
            if (height > container.clientHeight + 0.5) {
                return block;
            }
        }
    }
    return null;
}

function markOmitted(section) {
    const count = Number(section.dataset.fitOmitted ?? 0) + 1;
    section.dataset.fitOmitted = String(count);
    const line = section.querySelector(':scope > .print-omitted');
    if (line) {
        const noun = count === 1 ? section.dataset.fitOne : section.dataset.fitMany;
        line.textContent = `${count} more ${noun} in the web edition.`;
        line.removeAttribute('hidden');
    }
}

function writeNote(page, dropped, details, summarized) {
    const note = page.querySelector('[data-fit-note]');
    if (!note) {
        return;
    }
    const parts = [];
    if (dropped > 0) {
        parts.push(`${dropped} ${dropped === 1 ? 'story' : 'stories'} left out`);
    }
    if (details > 0) {
        parts.push(`calendar names and locations left out for ${details} ${details === 1 ? 'event' : 'events'}`);
    }
    if (summarized > 0) {
        parts.push(`${summarized} ${summarized === 1 ? 'message' : 'messages'} not in full`);
    }
    note.textContent = parts.length === 0 ? 'Complete edition' : `${parts.join(' · ')} · See the web edition`;
}

function explain(page, over) {
    if (over.length === 1 && over[0] === page) {
        return 'The masthead and notices leave no room for the stories on one Legal sheet.';
    }
    const details = over.map(column => {
        const inches = Math.max(0.1, excess(column) / PX_PER_INCH);
        return `the ${column.dataset.fitLabel ?? 'column'} needs ${inches.toFixed(1)} in more`;
    });
    return `The required stories don't fit on one Legal sheet: ${details.join(' and ')}, even with optional stories `
        + 'left out and full messages shortened to summaries. Use the web edition, or try the other layout.';
}
