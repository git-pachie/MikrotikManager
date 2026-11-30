(() => {
    const pane = document.querySelector('[data-usage-url]');
    if (!pane) return;

    const period = pane.querySelector('#usage-period');
    const status = pane.querySelector('[data-usage-status]');
    const retry = pane.querySelector('[data-usage-retry]');
    const results = pane.querySelector('[data-usage-results]');
    const chart = pane.querySelector('[data-usage-chart]');
    const axis = pane.querySelector('[data-usage-axis]');
    const bars = pane.querySelector('[data-usage-bars]');
    const values = pane.querySelector('[data-usage-values]');
    const uploadTotal = pane.querySelector('[data-usage-upload]');
    const downloadTotal = pane.querySelector('[data-usage-download]');
    const units = ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB', 'EiB'];
    const number = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });
    const time = { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' };
    const date = { month: 'short', day: 'numeric' };
    const fullDate = { ...date, year: 'numeric' };
    const month = { month: 'short', year: 'numeric' };
    const year = { year: 'numeric' };
    const labelOptions = { Hours: [time, { ...fullDate, ...time }], Day: [date, fullDate],
        Week: [date, fullDate], Month: [month, month], Year: [year, year] };
    let loadedPeriod;
    let request;

    function formatBytes(bytes) {
        if (bytes === null) return 'No data';
        let unit = 0;
        while (bytes >= 1024 && unit < units.length - 1) {
            bytes /= 1024;
            unit++;
        }
        return number.format(bytes) + ' ' + units[unit];
    }

    function element(tag, className, text) {
        const node = document.createElement(tag);
        if (className) node.className = className;
        if (text !== undefined) node.textContent = text;
        return node;
    }

    function render(buckets, selected) {
        const [shortOptions, fullOptions] = labelOptions[selected];
        const shortLabel = new Intl.DateTimeFormat(undefined, { ...shortOptions, timeZone: 'Asia/Singapore' });
        const fullLabel = new Intl.DateTimeFormat(undefined, { ...fullOptions, timeZone: 'Asia/Singapore' });
        const peak = Math.max(0, ...buckets.flatMap(bucket => [bucket.uploadBytes ?? 0, bucket.downloadBytes ?? 0]));
        const magnitude = 10 ** Math.floor(Math.log10(Math.max(1, peak) / 4));
        const step = Math.max(1, Math.ceil(peak / (4 * magnitude)) * magnitude);
        const scale = step * 4;
        let upload = null;
        let download = null;

        chart.classList.toggle('hourly', selected === 'Hours');
        axis.replaceChildren(...[4, 3, 2, 1, 0].map(i => element('span', '', formatBytes(i * step))));
        const columns = [];
        const rows = [];
        for (const bucket of buckets) {
            const start = new Date(bucket.startsAt);
            const label = fullLabel.format(start);
            const column = element('div', 'customer-usage-column');
            const pair = element('div', 'customer-usage-pair');
            column.title = label + ' | Download ' + formatBytes(bucket.downloadBytes) + ' | Upload ' + formatBytes(bucket.uploadBytes);
            for (const [bytes, direction] of [[bucket.downloadBytes, 'download'], [bucket.uploadBytes, 'upload']]) {
                const bar = element('span', 'usage-bar usage-' + direction);
                bar.style.height = (100 * (bytes ?? 0) / scale) + '%';
                pair.append(bar);
            }
            column.append(pair, element('span', 'customer-usage-label', shortLabel.format(start)));
            columns.push(column);

            const row = element('tr');
            const heading = element('th', '', label);
            heading.scope = 'row';
            row.append(heading, element('td', '', formatBytes(bucket.downloadBytes)), element('td', '', formatBytes(bucket.uploadBytes)));
            rows.push(row);
            if (bucket.uploadBytes !== null) upload = (upload ?? 0) + bucket.uploadBytes;
            if (bucket.downloadBytes !== null) download = (download ?? 0) + bucket.downloadBytes;
        }
        bars.replaceChildren(...columns);
        values.replaceChildren(...rows);
        uploadTotal.textContent = formatBytes(upload);
        downloadTotal.textContent = formatBytes(download);
        status.textContent = upload === null && download === null ? 'No usage was recorded in this period.' : '';
        results.hidden = false;
    }

    async function load() {
        const selected = period.value;
        request?.abort();
        const current = new AbortController();
        request = current;
        loadedPeriod = undefined;
        results.hidden = true;
        retry.hidden = true;
        status.textContent = 'Loading usage…';
        try {
            const url = new URL(pane.dataset.usageUrl, location.href);
            url.searchParams.set('period', selected);
            const response = await fetch(url, { signal: current.signal, headers: { Accept: 'application/json' } });
            if (!response.ok) throw new Error('Usage request failed');
            const data = await response.json();
            if (current.signal.aborted) return;
            render(data.buckets, selected);
            loadedPeriod = selected;
        } catch {
            if (current.signal.aborted) return;
            status.textContent = 'Usage could not be loaded.';
            retry.hidden = false;
        } finally {
            if (request === current) request = undefined;
        }
    }

    function onTabVisible() {
        if (!pane.hidden && !request && loadedPeriod !== period.value) void load();
    }

    period.addEventListener('change', load);
    retry.addEventListener('click', load);
    new MutationObserver(onTabVisible).observe(pane, { attributes: true, attributeFilter: ['hidden'] });
    onTabVisible();
})();
