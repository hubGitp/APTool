const ICONS = {
  overview: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="3" width="7" height="7" rx="2"/><rect x="14" y="3" width="7" height="7" rx="2"/><rect x="3" y="14" width="7" height="7" rx="2"/><rect x="14" y="14" width="7" height="7" rx="2"/></svg>',
  dragon: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M4 6h7M4 12h10M4 18h6"/><circle cx="18" cy="6" r="2"/><circle cx="18" cy="18" r="2"/><path d="M14 12h2a2 2 0 0 0 2-2V8"/></svg>',
  realtime: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="5" width="18" height="12" rx="3"/><path d="M8 21h8M12 17v4"/><path d="m10 9 4 2-4 2V9Z"/></svg>',
  map: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="m9 18-5 2V6l5-2 6 2 5-2v14l-5 2-6-2Z"/><path d="M9 4v14M15 6v14"/><circle cx="12" cy="10" r="1.6"/></svg>',
  home: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="m3 11 9-8 9 8"/><path d="M5 10v10h14V10"/><path d="M9 20v-5h6v5"/></svg>',
  gacha: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="m12 3 1.8 5.2L19 10l-5.2 1.8L12 17l-1.8-5.2L5 10l5.2-1.8L12 3Z"/><path d="m19 16 .8 2.2L22 19l-2.2.8L19 22l-.8-2.2L16 19l2.2-.8L19 16Z"/></svg>',
  settings: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.7 1.7 0 0 0 .3 1.9l.1.1-2.8 2.8-.1-.1a1.7 1.7 0 0 0-1.9-.3 1.7 1.7 0 0 0-1 1.6V21h-4v-.1a1.7 1.7 0 0 0-1-1.6 1.7 1.7 0 0 0-1.9.3l-.1.1L4.2 17l.1-.1a1.7 1.7 0 0 0 .3-1.9 1.7 1.7 0 0 0-1.6-1H3v-4h.1a1.7 1.7 0 0 0 1.6-1 1.7 1.7 0 0 0-.3-1.9L4.2 7 7 4.2l.1.1a1.7 1.7 0 0 0 1.9.3 1.7 1.7 0 0 0 1-1.6V3h4v.1a1.7 1.7 0 0 0 1 1.6 1.7 1.7 0 0 0 1.9-.3l.1-.1L19.8 7l-.1.1a1.7 1.7 0 0 0-.3 1.9 1.7 1.7 0 0 0 1.6 1h.1v4h-.1a1.7 1.7 0 0 0-1.6 1Z"/></svg>'
};

const NAV = [
  { id: 'overview', label: '总览', icon: ICONS.overview },
  { id: 'dragon', label: '一条龙', icon: ICONS.dragon, badge: '日常' },
  { id: 'realtime', label: '实时辅助', icon: ICONS.realtime },
  { id: 'map', label: '地图与路线', icon: ICONS.map },
  { id: 'home', label: '家园自动化', icon: ICONS.home },
  { id: 'gacha', label: '抽卡分析', icon: ICONS.gacha },
  { id: 'settings', label: '设置与诊断', icon: ICONS.settings }
];

function shell() {
  const page = document.body.dataset.page || 'overview';
  const titlebar = document.getElementById('titlebar');
  const sidebar = document.getElementById('sidebar');
  const statusbar = document.getElementById('statusbar');
  if (titlebar) {
    titlebar.className = 'titlebar';
    titlebar.innerHTML = `
      <div class="brand">
        <div class="logo">✦</div>
        <div><div class="brand-name">星原工具</div><div class="brand-sub">XINGYUAN TOOLKIT</div></div>
      </div>
      <div class="titlebar-center"><span class="game-dot"></span> 蓝色星原：旅谣 <span class="faint">·</span> 国服 <span class="faint">·</span> 1920×1080</div>
      <div class="titlebar-right">
        <span class="chip green">前台运行</span>
        <div class="win-controls"><button class="win-btn">—</button><button class="win-btn">□</button><button class="win-btn close">×</button></div>
      </div>`;
  }
  if (sidebar) {
    sidebar.className = 'sidebar';
    sidebar.innerHTML = `
      <div class="nav">
        ${NAV.slice(0, 6).map(n => `
          <div class="nav-item ${n.id === page ? 'active' : ''}">
            <span class="ico">${n.icon}</span><span>${n.label}</span>${n.badge ? `<span class="badge">${n.badge}</span>` : ''}
          </div>`).join('')}
      </div>
      <div class="nav-sep"></div>
      <div class="nav-label">SYSTEM</div>
      <div class="nav">
        ${NAV.slice(6).map(n => `
          <div class="nav-item ${n.id === page ? 'active' : ''}">
            <span class="ico">${n.icon}</span><span>${n.label}</span>
          </div>`).join('')}
      </div>
      <div class="sidebar-card">
        <div class="k">本周节省</div>
        <div class="v">6h 24m</div>
        <div class="s">比上周多 1h 12m · 仍保持前台</div>
        <div class="progress" style="margin-top:9px"><i style="width:64%"></i></div>
      </div>
      <div class="sidebar-foot"><span>v0.9.0 · 预览版</span><span>Worker 正常</span></div>`;
  }
  if (statusbar) {
    statusbar.className = 'statusbar';
    statusbar.innerHTML = `
      <span class="group"><span class="dot g"></span> App</span><span class="sep"></span>
      <span class="group"><span class="dot g"></span> Worker 已连接</span><span class="sep"></span>
      <span class="group"><span class="dot g"></span> Locator 25 FPS</span><span class="sep"></span>
      <span class="group"><span class="dot g"></span> WGC 60 FPS</span><span class="sep"></span>
      <span class="group"><span class="dot b"></span> OCR 12 ms</span><span class="sep"></span>
      <span class="group">输入租约：空闲</span>
      <span class="right"><span>F9 暂停</span><span>F10 停止</span><span>2026-12-07 周一</span></span>`;
  }
}

document.addEventListener('DOMContentLoaded', shell);
