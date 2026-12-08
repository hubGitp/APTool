const { chromium } = require('playwright');
const path = require('path');
const { pathToFileURL } = require('url');

(async () => {
  const browser = await chromium.launch({
    executablePath: 'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe',
    headless: true
  });
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 }, deviceScaleFactor: 2 });
  const files = [
    ['index.html', '00-页面总览.png'],
    ['01-overview.html', '01-总览.png'],
    ['02-onedragon.html', '02-一条龙.png'],
    ['03-realtime.html', '03-实时辅助.png'],
    ['04-map.html', '04-地图与路线.png'],
    ['05-home.html', '05-家园自动化.png'],
    ['06-gacha.html', '06-抽卡分析.png'],
    ['07-settings.html', '07-设置与诊断.png']
  ];
  for (const [src, out] of files) {
    const url = pathToFileURL(path.join('D:\\APTool\\docs\\ui-design', src)).href;
    await page.goto(url, { waitUntil: 'networkidle' });
    await page.waitForTimeout(800);
    await page.screenshot({ path: path.join('D:\\APTool\\docs\\ui-design', out), fullPage: false });
    console.log('shot', out);
  }
  await browser.close();
})();
