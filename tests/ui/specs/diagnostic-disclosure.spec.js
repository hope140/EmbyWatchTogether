
const { test, expect } = require('@playwright/test');

const requests = page => page.evaluate(() => window.__wtFixture.apiCalls.filter(x => x.path.endsWith('/Diagnostics')).length);
async function open(page) {
  await page.goto('/?scenario=admin-member&locale=en-US');
  const toggle = page.locator('button[data-act=diagnostics]');
  await expect(toggle).toBeVisible();
  return { toggle, panel: page.locator('.wt-diagnostics'), refresh: page.locator('[data-action=diagnostics-refresh]') };
}

for (const width of [320, 390]) {
  test('diagnostics toggles from one place at ' + width + 'px', async ({page}) => {
    await page.setViewportSize({width,height:568});
    const {toggle,panel,refresh}=await open(page);
    await expect(page.locator('.wt-roomMembership + .wt-diagnosticAction button[data-act=diagnostics]')).toBeVisible();
    await expect(toggle).toHaveAttribute('aria-expanded','false');
    await expect(panel).toBeHidden();
    const fixedToggle=await toggle.elementHandle();
    await toggle.focus();
    await toggle.press('Enter');
    await expect(toggle).toHaveAttribute('aria-expanded','true');
    await expect(toggle).toHaveText('Hide diagnostics');
    await expect(refresh).toBeVisible();
    await expect.poll(async () => (await refresh.boundingBox()).y + (await refresh.boundingBox()).height).toBeLessThanOrEqual(569);
    await expect(refresh).toHaveAttribute('aria-disabled','false');
    const exportButton=page.locator('.wt-diagnosticAction [data-action=exportDiagnostics]');
    await expect(exportButton).toHaveText('Export diagnostics');
    await expect(exportButton).toBeEnabled();
    const a=await refresh.boundingBox(), b=await exportButton.boundingBox();
    expect(a.y).toBe(b.y);
    const t=await toggle.boundingBox();
    expect(Math.abs(a.x-t.x)).toBeLessThanOrEqual(1);
    expect(Math.abs(b.x+b.width-(t.x+t.width))).toBeLessThanOrEqual(1);
    const resync=await page.locator('.wt-roomActions--playback [data-act=resync]').boundingBox();
    expect(Math.abs(resync.width-t.width)).toBeLessThanOrEqual(1);
    expect(b.x).toBeGreaterThan(a.x);
    expect(Math.abs(a.width-b.width)).toBeLessThanOrEqual(1);
    await expect.poll(() => requests(page)).toBe(1);
    await toggle.press('Space');
    await expect(panel).toBeHidden();
    await expect(refresh).toBeHidden();
    await expect(exportButton).toBeHidden();
    await expect(toggle).toBeFocused();
    expect(await fixedToggle.evaluate(node=>node.isConnected)).toBe(true);
    expect(await requests(page)).toBe(1);
    await toggle.click();
    await refresh.click();
    await expect.poll(() => requests(page)).toBe(2);
    await expect(refresh).toHaveAttribute('aria-disabled','false');
  });
}

for (const failure of [false,true]) {
  test('closing while loading stays closed after ' + (failure ? 'error' : 'success'), async ({page}) => {
    const {toggle,panel,refresh}=await open(page);
    await page.evaluate(value=>{window.__wtFixture.setDiagnosticDelay(1100);window.__wtFixture.setDiagnosticFailure(value)},failure);
    await toggle.click();
    await expect(refresh).toHaveAttribute('aria-disabled','true');
    await expect(page.locator('.wt-diagnosticAction [data-action=exportDiagnostics]')).toBeDisabled();
    await toggle.click();
    await expect(page.locator('.wt-roomMembership + .wt-diagnosticAction button[data-act=diagnostics]')).toBeVisible();
    await expect(toggle).toHaveAttribute('aria-expanded','false');
    await expect.poll(() => refresh.getAttribute('aria-disabled')).toBe('false');
    await expect(panel).toBeHidden();
    expect(await requests(page)).toBe(1);
  });
}

test('refresh state follows the current card after a rebuild', async ({page}) => {
  const {toggle,refresh}=await open(page);
  await page.evaluate(()=>window.__wtFixture.setDiagnosticDelay(1400));
  await toggle.click();
  await expect(refresh).toHaveAttribute('aria-disabled','true');
  const before=await toggle.elementHandle();
  await page.evaluate(()=>{
    const f=window.__wtFixture;
    f.setRooms(f.getRooms().map(room=>({...room,Name:'Rebuilt room'})));
    f.refresh();
  });
  await expect(page.locator('.wt-roomName')).toHaveText('Rebuilt room');
  expect(await before.evaluate(node=>node.isConnected)).toBe(false);
  await expect(toggle).toHaveAttribute('aria-expanded','true');
  await expect(toggle).toBeEnabled();
  await expect(refresh).toHaveAttribute('aria-disabled','false');
  await refresh.click();
  await expect.poll(()=>requests(page)).toBe(2);
});
