// Offline WebKit regression checks. Run with node --test and Playwright installed.
const { test, before, after } = require('node:test');
const { strict: assert } = require('node:assert');
const { webkit } = require('playwright');
const fs = require('node:fs');
const html = fs.readFileSync('Jellyfin.Plugin.JellySeeNotifications/Configuration/configPage.html', 'utf8');
let browser;
before(async () => { browser = await webkit.launch({ executablePath: process.env.WEBKIT_PATH }); });
after(async () => { await browser?.close(); });

async function fixture(t, failure) {
    const page = await browser.newPage({ viewport: { width: 320, height: 640 }, offline: true });
    t.after(() => page.close());
    await page.evaluate(failure => {
        window.calls = 0;
        window.errors = [];
        window.saves = [];
        window.saved = { Enabled: true, Secret: '' };
        window.result = { health: 'not', causes: [], status: { ErrorCode: 'none', IndexCount: 1, OutboxDepth: 0, BaselineLibrariesRemaining: 0 } };
        window.Dashboard = {
            showLoadingMsg() {}, hideLoadingMsg() {}, processPluginConfigurationUpdateResult() {},
            alert(message) { errors.push(message); }
        };
        window.ApiClient = {
            getPluginConfiguration: async () => { if (failure === 'load') throw Error(); return { ...saved }; },
            updatePluginConfiguration: async (_, config) => {
                if (failure === 'save') throw Error();
                saves.push(config.Secret);
                saved = config;
            },
            getUrl: route => route,
            getJSON: async () => {
                calls++;
                if (failure === 'read') throw Error();
                return result;
            }
        };
    }, failure);
    await page.setContent(html);
    await page.dispatchEvent('#JellySeeNotificationsPage', 'pageshow');
    return page;
}

async function submit(page, secret, clear = false) {
    await page.evaluate(({secret, clear}) => {
        if (clear) document.querySelector('#ClearSecret').checked = true;
        document.querySelector('#Secret').value = secret;
        document.querySelector('form').dispatchEvent(new Event('submit', { cancelable: true }));
    }, { secret, clear });
}
test('Show setup, wait, failure time, action, contact and last alert on a phone', async t => {
    const page = await fixture(t);
    assert.match(await page.innerText('#Status'), /not set up/i);
    for (const [health, code, state] of [['healthy','none','working'], ['healthy','relayUnreachable','waiting'], ['not','restartRequired','not working since']]) {
        await page.evaluate(({health, code}) => {
            saved.Secret = 'fixture';
            Object.assign(result, { health, lastContact: 1700000000, notWorkingSince: 1700000500 });
            Object.assign(result.status, { ErrorCode: code, LastAckAt: 1700000000 });
            document.querySelector('#JellySeeNotificationsPage').dispatchEvent(new Event('pageshow'));
        }, { health, code });
        assert.match((await page.innerText('#Status')).toLowerCase(), new RegExp(state));
    }
    const text = await page.innerText('body');
    assert.match(text, /restart jellyfin/i);
    assert.match(text, /last contact.*2023/i);
    assert.match(text, /last alert.*2023/i);
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
});
test('Refresh after saving and reset Clear before a replacement', async t => {
    const page = await fixture(t);
    const reads = await page.evaluate(() => calls);
    await submit(page, '', true);
    await submit(page, '  replacement  ');
    assert.deepEqual(await page.evaluate(() => saves), ['', 'replacement']);
    assert.equal(await page.evaluate(() => calls), reads + 2);
    assert.equal(await page.inputValue('#Secret'), '');
});
test('Reject oversized values without truncation', async t => {
    const page = await fixture(t);
    await submit(page, 'x'.repeat(4097));
    assert.deepEqual(await page.evaluate(() => saves.length), 0);
    assert.match(await page.innerText('body'), /4,?096/);
});
test('Show settings load errors and prevent an accidental overwrite', async t => {
    const page = await fixture(t, 'load');
    assert.match(await page.innerText('body'), /could not load settings/i);
    assert.ok(await page.isDisabled('button[type=submit]'));
});
for (const failure of ['read','save']) test('Show ' + failure + ' errors', async t => {
    const page = await fixture(t, failure);
    if (failure === 'save') await submit(page, 'replacement');
    assert.match(await page.innerText('body'), failure === 'save' ? /could not save/i : /could not (load|read|refresh).*status/i);
});
test('Unreadable configuration blocks even a form submission', async t => {
    const page = await fixture(t);
    await page.evaluate(() => {
        result.readFailed = true;
        document.querySelector('#JellySeeNotificationsPage').dispatchEvent(new Event('pageshow'));
    });
    await submit(page, 'replacement');
    assert.deepEqual(await page.evaluate(() => saves), []);
    assert.ok(await page.isDisabled('button[type=submit]'));
    assert.match(await page.innerText('#Action'), /restore.*restart/i);
});
for (const [code, action] of [['invalidConfiguration', /XML/i], ['indexFull', /permanent.*backup|back up.*index/i]]) {
    test('Owner can act on ' + code, async t => {
        const page = await fixture(t);
        await page.evaluate(code => {
            saved.Secret = 'fixture';
            result.status.ErrorCode = code;
            document.querySelector('#JellySeeNotificationsPage').dispatchEvent(new Event('pageshow'));
        }, code);
        assert.match(await page.innerText('#Action'), action);
    });
}
for (const id of ['Enabled', 'Secret']) test(id + ' has an associated description', async t => {
    const page = await fixture(t);
    const description = await page.locator('#' + id).evaluate(input =>
        document.getElementById(input.getAttribute('aria-describedby'))?.textContent);
    assert.match(description || '', id === 'Secret' ? /blank to keep/i : /send library changes/i);
});
