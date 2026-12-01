const { test, expect } = require('@playwright/test');

test('暂离后的新名单不受写入前的列表和状态响应影响', async ({ page }) => {
  await page.goto('/?scenario=active');
  const leave = page.locator('[data-act=leave]');
  await expect(leave).toBeEnabled();
  await expect(page.locator('.wt-roomMedia')).toContainText('山海之间');

  await page.evaluate(() => {
    const fixture = window.__wtFixture;
    clearInterval(fixture.view.view._wtTimer);
    const get = ApiClient.getJSON;
    const send = ApiClient.fetch;

    let holdState = true;
    let holdList = false;
    ApiClient.getJSON = path => {
      if (holdState && path.endsWith('/State')) {
        holdState = false;
        const response = get(path).then(state => ({ ...state, IsAdmin: true, CanEnd: true }));
        return new Promise(resolve => { window.releaseOldState = () => resolve(response); });
      }
      if (holdList && path.startsWith('WatchTogether/Rooms?')) {
        holdList = false;
        const response = get(path);
        return new Promise(resolve => { window.releaseOldList = () => resolve(response); });
      }
      return get(path);
    };
    ApiClient.fetch = options => {
      if (!options.url.endsWith('/Leave')) return send(options);
      return new Promise(resolve => {
        window.finishLeave = () => {
          fixture.setRooms(fixture.getRooms().map(room => ({
            ...room, IsAdmin: false, CanEnd: false, CurrentUserJoined: false,
            JoinedParticipantUserIds: ['user-b'], State: 'Waiting', StatusReason: 'member_left'
          })));
          resolve(send(options));
        };
      });
    };

    fixture.refresh();
    window.holdNextList = () => { holdList = true; fixture.refresh(); };
  });
  await expect.poll(() => page.evaluate(() => typeof window.releaseOldState)).toBe('function');
  await expect.poll(() => page.evaluate(() => !!window.__wtFixture.view.view._wtRoomsRequest)).toBe(false);
  await leave.click();
  await page.locator('[data-confirm=ok]').click();
  await expect.poll(() => page.evaluate(() => typeof window.finishLeave)).toBe('function');
  await page.evaluate(() => window.holdNextList());
  await expect.poll(() => page.evaluate(() => typeof window.releaseOldList)).toBe('function');
  await page.evaluate(() => window.finishLeave());
  await expect.poll(() => page.evaluate(() => window.__wtFixture.toasts.length)).toBe(1);
  await page.evaluate(() => window.releaseOldList());

  const join = page.locator('[data-act=join]');
  await expect(join).toBeEnabled();
  await page.evaluate(() => window.releaseOldState());
  await expect.poll(() => page.evaluate(() => !!window.__wtFixture.view.view._wtMediaFlights['room-1'])).toBe(false);
  await expect(join).toBeEnabled();
  await expect(leave).toHaveCount(0);
  await expect(page.locator('[data-act=pause], [data-act=resync], [data-act=participantResync], [data-act=delete]')).toHaveCount(0);
  await expect(page.locator('.wt-roomMedia')).not.toContainText('山海之间');
});

test('单房状态更新播放显示，名单仍决定成员和按钮权限', async ({ page }) => {
  await page.goto('/?scenario=active');
  await expect(page.locator('.wt-roomMedia')).toContainText('山海之间');
  await page.evaluate(() => {
    const get = ApiClient.getJSON;
    ApiClient.getJSON = path => path.endsWith('/State') ? get(path).then(state => ({
      ...state, State: 'Waiting', StatusReason: 'different_video',
      Name: '旧房间名', CurrentUserJoined: false, IsAdmin: true, CanEnd: false,
    })) : get(path);
    window.__wtFixture.refresh();
  });

  await expect(page.locator('.wt-roomState')).toHaveText('视频不一致');
  await expect(page.locator('.wt-roomName')).not.toHaveText('旧房间名');
  await expect(page.locator('[data-act=leave]')).toBeEnabled();
  await expect(page.locator('[data-act=join], [data-act=pause], [data-act=resync]')).toHaveCount(0);
  await expect(page.locator('[data-act=delete]')).toBeEnabled();
});

test('新加入完成后，同房间较早的暂离通知不会迟到显示', async ({ page }) => {
  await page.goto('/?scenario=active&toast_mode=slow');
  await expect(page.locator('[data-act=leave]')).toBeEnabled();
  await page.evaluate(() => {
    const fixture = window.__wtFixture;
    const send = ApiClient.fetch;
    ApiClient.fetch = options => {
      const joined = options.url.endsWith('/Join');
      if (joined || options.url.endsWith('/Leave')) {
        fixture.setRooms(fixture.getRooms().map(room => ({
          ...room, CurrentUserJoined: joined,
          JoinedParticipantUserIds: joined ? ['user-a', 'user-b'] : ['user-b']
        })));
      }
      return send(options);
    };
  });

  await page.locator('[data-act=leave]').click();
  await page.locator('[data-confirm=ok]').click();
  await expect(page.locator('[data-act=join]')).toBeEnabled();
  await expect.poll(() => page.evaluate(() => typeof window.__wtFixture.finishToast)).toBe('function');
  await page.evaluate(() => { window.finishOldToast = window.__wtFixture.finishToast; });

  await page.locator('[data-act=join]').click();
  await expect(page.locator('[data-act=leave]')).toBeEnabled();
  await expect.poll(() => page.evaluate(() => window.__wtFixture.finishToast !== window.finishOldToast)).toBe(true);
  await page.evaluate(async () => {
    window.__wtFixture.finishToast();
    window.finishOldToast();
    await Promise.resolve();
    await Promise.resolve();
  });
  await expect.poll(() => page.evaluate(() => window.__wtFixture.toasts)).toEqual(['已加入，请双方打开同一视频。']);
});
