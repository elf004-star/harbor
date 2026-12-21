'use strict';
const $ = id => document.getElementById(id);
const paths = {
  wifi: 'M2 8a16 16 0 0 1 20 0M5.5 12a11 11 0 0 1 13 0M9 16a5 5 0 0 1 6 0M12 20h.01',
  settings: 'M10 3h4l.7 2.4 2 .9 2.3-1.1 2.1 3.5-1.8 1.8v3l1.8 1.8-2.1 3.5-2.3-1.1-2 .9L14 21h-4l-.7-2.4-2-.9L5 18.8l-2.1-3.5 1.8-1.8v-3L2.9 8.7 5 5.2l2.3 1.1 2-.9z M15 12a3 3 0 1 1-6 0 3 3 0 1 1 6 0',
  right: 'M9 5l7 7-7 7', down: 'M12 3v17m-7-7 7 7 7-7', up: 'M12 21V4m-7 7 7-7 7 7',
  search: 'M18 10.5a7.5 7.5 0 1 1-15 0 7.5 7.5 0 0 1 15 0M16 16l5 5',
  desktop: 'M4 3.5h16q2 0 2 2v10q0 2-2 2H4q-2 0-2-2v-10q0-2 2-2M12 18v3m-4 0h8',
  phone: 'M8 2h8q2 0 2 2v16q0 2-2 2H8q-2 0-2-2V4q0-2 2-2M11 19h2',
  printer: 'M6 8V3h12v5M6 18H4q-2 0-2-2v-6q0-2 2-2h16q2 0 2 2v6q0 2-2 2h-2M6 14h12v7H6zM17 11h1',
  other: 'M5 10V7a7 7 0 0 1 14 0v3M5 14v3a7 7 0 0 0 14 0v-3M5 12h.1M19 12h.1M12 12h.1',
  sliders: 'M3 7h3m5 0h10M3 17h10m5 0h3M11 7a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0M18 17a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0',
  close: 'M6 6l12 12M18 6 6 18', minus: 'M5 12h14', plus: 'M5 12h14M12 5v14',
  external: 'M10 5H5v14h14v-5M13 3h8v8M21 3l-10 10',
  info: 'M22 12a10 10 0 1 1-20 0 10 10 0 1 1 20 0M12 11v5m0-9v.4'
};
const icon = name => '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="' +
  (name === 'wifi' ? 2.7 : 1.85) + '" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="' + paths[name] + '"/></svg>';
document.querySelectorAll('[data-icon]').forEach(el => { el.innerHTML = icon(el.dataset.icon); });
const post = (action, data = {}) => window.chrome.webview.postMessage({ action, ...data });
const text = (id, value) => { $(id).textContent = value; };
const priorities = ['低','普通','高'];
const nameOf = d => d.alias || d.name || '未知设备';
const deviceType = d => {
  const name = d.name + ' ' + d.alias;
  if (/iphone|ipad|phone|android|手机|平板|huawei|vivo|oppo|xiaomi|redmi|honor|galaxy/i.test(name)) return 'phone';
  if (/^NPI[0-9A-F]{6}|printer|打印机|laserjet/i.test(name)) return 'printer';
  if (/desktop|laptop|macbook|电脑|pc-|笔记本/i.test(name)) return 'desktop';
  return 'other';
};
function units(bytes, rate = false) {
  const unit = ['B','KB','MB','GB','TB','PB'];
  const power = Math.max(rate ? 1 : 0, Math.min(5, Math.floor(Math.log(Math.max(1,bytes)) / Math.log(1024))));
  const value = bytes / 1024 ** power;
  const digits = value === 0 || !power || value >= 100 ? 0 : value >= 10 ? 1 : 2;
  return [value.toFixed(digits), unit[power] + (rate ? '/s' : '')];
}
const amount = bytes => units(bytes).join(' ');
const dateText = time => new Date(time).toLocaleString('zh-CN', {month:'2-digit', day:'2-digit',hour:'2-digit',minute:'2-digit',hour12:false});
const total = (list, key) => list.reduce((sum,d) => sum + d[key], 0);
let state, editing, tab = 'online', order = '', ascending = false, toastTimer;
let addressPreview = null, addressRequest = 0, deviceSaveRequest = null;
let slotDraft = null, slotRequest = 0, slotPreviewRequest = 0, slotSaveRequest = null;
let startup = null, startupRequest = 0, takeOver = false;
const historyPoints = [];
const rows = new Map();

function showToast(message) {
  clearTimeout(toastTimer);
  text('toast',message);
  $('toast').hidden = false;
  toastTimer = setTimeout(() => { $('toast').hidden = true; },2700);
}

function paintChart() {
  const canvas = $('graph');
  const w = canvas.clientWidth, h = canvas.clientHeight;
  const scale = window.devicePixelRatio || 1;
  canvas.width = Math.round(w * scale);
  canvas.height = Math.round(h * scale);
  const ctx = canvas.getContext('2d');
  ctx.scale(scale,scale);
  const bottom = h - 24, left = 4, right = w - 4;
  ctx.font = '11px "Segoe UI","Microsoft YaHei UI",sans-serif';
  ctx.fillStyle = '#8a97a9';
  ctx.strokeStyle = '#e5ebf1';
  ctx.lineWidth = 1;
  for(let i=0;i<4;i++) {
    const y = Math.round(7 + (bottom-7)*i/3) + .5;
    ctx.setLineDash(i === 3 ? [] : [4,4]);
    ctx.beginPath(); ctx.moveTo(left,y); ctx.lineTo(right,y); ctx.stroke();
  }
  ctx.setLineDash([]);
  ['60 秒前','45 秒前','30 秒前','15 秒前','现在'].forEach((label,i) => {
    ctx.textAlign = i === 0 ? 'left' : i === 4 ? 'right' : 'center';
    ctx.fillText(label, left + i*(right-left)/4, h-4);
  });
  const peak = Math.max(1024,...historyPoints.flatMap(p => [p.rx,p.tx]));
  const x = p => right - (right-left)*(state.time-p.time)/60000;
  for (const [field,color] of [['tx','#7281ee'],['rx','#02aa8c']]) {
    const points = historyPoints.filter(p => p.time >= state.time - 60000);
    if (!points.length) continue;
    const y = p => bottom - (bottom-10)*p[field]/peak;
    const last = points.at(-1), first = points[0];
    const gradient = ctx.createLinearGradient(0,0,0,bottom);
    gradient.addColorStop(0,color + '36'); gradient.addColorStop(1,color + '03');
    ctx.beginPath(); ctx.moveTo(x(first),y(first));
    for (let i=1;i<points.length;i++) {
      const prev = points[i-1], curr = points[i];
      const mid = (x(prev)+x(curr))/2;
      ctx.bezierCurveTo(mid,y(prev),mid,y(curr),x(curr),y(curr));
    }
    ctx.lineWidth = 2;
    ctx.strokeStyle = color; ctx.stroke();
    ctx.lineTo(x(last),bottom); ctx.lineTo(x(first),bottom); ctx.closePath();
    ctx.fillStyle = gradient; ctx.fill();
    ctx.fillStyle = color; ctx.beginPath(); ctx.arc(x(last),y(last),3,0,Math.PI*2); ctx.fill();
  }
}
new ResizeObserver(paintChart).observe($('graph'));
$('graph').onpointermove = e => {
  if (!historyPoints.length) return;
  const w = $('graph').clientWidth;
  const time = state.time - (1 - e.offsetX/w)*60000;
  const p = historyPoints.reduce((a,b) => Math.abs(time-a.time) < Math.abs(time-b.time) ? a : b);
  const info = $('hover');
  info.hidden = Math.abs(time-p.time)>1500;
  info.textContent = new Date(p.time).toLocaleTimeString('zh-CN') + '\n下载  ' + units(p.rx,true).join(' ') + '\n上传  ' + units(p.tx,true).join(' ');
  info.style.left = Math.max(0,Math.min(w-info.offsetWidth,e.offsetX+12)) + 'px';
};
$('graph').onpointerleave = () => { $('hover').hidden = true; };

function value(el, number, unit) {
  el.replaceChildren(document.createTextNode(number));
  if (unit) {
    const small = document.createElement('small');
    small.textContent = unit;
    el.append(small);
  }
}
function createRow(key) {
  const row = document.createElement('div');
  row.className = 'row entry';
  row.innerHTML = '<div class="identity"><div class="tile"></div><div><div class="label"></div><div class="detail"></div></div></div>' +
    '<div class="value"></div><div class="value"></div><div class="value"></div><div class="status"></div>' +
    '<div class="priority"></div><button class="icon" title="管理设备">' + icon('sliders') + '</button>';
  row.onclick = () => manage(key);
  rows.set(key,row);
  return row;
}
function renderList() {
  if (!state) return;
  const filter = $('search').value.toLowerCase().trim();
  const matches = state.devices.filter(d => d.online === (tab === 'online') &&
    [d.name,d.alias,d.ip,d.mac,d.fixedIp || ''].some(v => v.toLowerCase().includes(filter)));
  const sortKey = d => {
    if (order === 'name') return nameOf(d);
    if (order === 'usage') return d.down + d.up;
    if (order === 'limit') return d.limit < 0 ? Infinity : d.limit;
    if (order) return d[order];
    return d.online ? -d.arrival : d.last;
  };
  matches.sort((a,b) => {
    const x = sortKey(a), y = sortKey(b);
    const cmp = order === 'name' ? x.localeCompare(y,'zh-CN') : x-y;
    return (ascending ? cmp : -cmp) || a.key-b.key;
  });
  const box = $('devices');
  const ids = new Set(matches.map(d => d.key));
  for (const [id,row] of rows) {
    if(!ids.has(id)) { row.remove(); rows.delete(id); }
  }
  matches.forEach((d,i) => {
    const row = rows.get(d.key) || createRow(d.key);
    const [identity,rx,tx,usage,limit,priority,button] = row.children;
    const type = deviceType(d);
    const tile = identity.firstElementChild;
    tile.className = 'tile ' + type;
    tile.innerHTML = icon(type) + '<i class="led ' + (d.state === 'active' ? 'on' : d.state) + '"></i>';
    const name = nameOf(d);
    button.setAttribute('aria-label','管理 ' + name);
    identity.querySelector('.label').textContent = name;
    identity.title = name + '\n' + d.mac;
    const detail = identity.querySelector('.detail');
    detail.className = 'detail ' + d.state;
    const status = { waiting:'等待名额', paused:'已暂停', pending:'待生效' }[d.state];
    detail.textContent = !d.online ? dateText(d.last) + ' 离线' : [status,d.ip || '正在获取 IP'].filter(Boolean).join(' · ');
    if (d.fixedIp) {
      const label = reservationLabel(d.fixedIpState);
      detail.textContent += ' · ' + label;
      detail.classList.toggle('conflict',!!d.addressIssue);
      identity.title += '\n固定 IP ' + d.fixedIp + ' · ' + label;
    }
    const speed = rate => d.online && state.live ? units(rate,true) : ['—'];
    value(rx,...speed(d.rx)); value(tx,...speed(d.tx));
    value(usage,...units(d.up + d.down));
    usage.title = '下载 ' + amount(d.down) + ' · 上传 ' + amount(d.up);
    limit.className = 'status ' + d.state;
    limit.textContent = d.limit < 0 ? '不限速' : d.limit === 0 ? '0 Mbps' : (d.limit / 1000) + ' Mbps';
    priority.innerHTML = '<span class="bars p' + d.priority + '"><i></i><i></i><i></i></span>' + priorities[d.priority];
    if (box.children[i] !== row) box.insertBefore(row,box.children[i] || null);
  });
  $('empty').hidden = !!matches.length;
  text('empty',filter ? '没有匹配的设备' : tab === 'online' ? '当前没有设备连接' : '暂无离线设备');
}

function render(data) {
  const slotsChanged = state?.slotRevision !== data.slotRevision;
  const sameQuota = state?.slotCapacity === data.slotCapacity && state?.slotSetting === data.slotSetting;
  state = data;
  const online = data.devices.filter(d => d.online);
  const n = online.length;
  const connected = data.clientCount ?? n;
  const waiting = online.filter(d => d.state === 'waiting').length;
  $('ssid').parentElement.classList.toggle('on',data.on);
  text('ssid',data.on ? data.ssid || '热点已开启' : data.issue ? '热点状态未知' : '热点未开启');
  const warning = data.issue || (!data.on ? '在 Windows 中开启移动热点后，这里会自动显示设备。' : '');
  $('notice').hidden = !warning;
  text('warning',warning + (data.on && !data.live ? '，计量和规则暂未生效' : ''));
  text('online',connected);
  text('capacity',data.capacity ? '/ ' + data.capacity + ' 台' : '台');
  text('waiting',waiting ? waiting + ' 台等待名额' : '');
  $('segments').innerHTML = Array.from({length:data.capacity},(_,i) => '<i class="' + (i<connected ? 'filled' : '') + '"></i>').join('');
  $('quota').firstChild.textContent = '上网名额 ' + (data.slots || '—');
  const rx = total(online,'rx'), tx = total(online,'tx');
  for(const [id,unit,number] of [['down','du',rx],['up','uu',tx]]) {
    const [rate,label] = units(number,true);
    text(id,data.live ? rate : '—'); text(unit,label);
  }
  if (data.sample && data.live) {
    if (historyPoints.length && data.time - historyPoints.at(-1).time > 3500) historyPoints.length = 0;
    historyPoints.push({time:data.time,rx,tx});
    while (historyPoints.length && data.time-historyPoints[0].time > 60000) historyPoints.shift();
  }
  if(!data.live) historyPoints.length = 0;
  paintChart();
  for (const [id,amount] of [['today',total(data.devices,'today')],['total',total(data.devices,'down')+total(data.devices,'up')]]) {
    const [v,u] = units(amount);
    $(id).innerHTML = data.since ? '<b>' + v + '</b><small>' + u + '</small>' : '—';
  }
  text('since',data.since ? '自 ' + dateText(data.since) + ' 起，按面板运行时间累计' : '等待流量计量');
  $('live').innerHTML = '<i class="led ' + (data.live?'on':'') + '"></i>' + (data.live?'实时计量中':'计量未启动');
  for(const btn of $('tabs').children) {
    btn.textContent = btn.dataset.tab === 'online' ? '在线 ' + n : '离线 ' + (data.devices.length-n);
  }
  renderList();
  const deviceReply = data.deviceSaveRequest != null;
  const currentDeviceSave = deviceReply && $('deviceDialog').open && data.deviceSaveRequest === deviceSaveRequest;
  if (currentDeviceSave) deviceSaveRequest = null;
  if ($('deviceDialog').open && !(currentDeviceSave && data.message === '已保存')) {
    const current = data.devices.find(d => d.key === editing);
    if (current) {
      updateDeviceUsage(current);
      if (currentDeviceSave && addressPreview) addressPreview.result = null;
      refreshAddress(current, !data.sample);
    }
  }
  const settingsOpen = $('settingsDialog').open;
  const slotReply = data.slotSaveRequest != null;
  const currentSave = slotReply && settingsOpen && data.slotSaveRequest === slotSaveRequest;
  if (currentSave) slotSaveRequest = null;
  if (settingsOpen && slotsChanged && !(currentSave && data.message === '已保存')) {
    requestSlotPreview({keepPreview: sameQuota});
  } else if (currentSave) renderSlotControls();
  if (data.message && (!slotReply || currentSave) && (!deviceReply || currentDeviceSave)) {
    if (data.message === '已保存') {
      if (currentDeviceSave) $('deviceDialog').close();
      if (currentSave) $('settingsDialog').close();
      showToast(currentSave || data.live ? '设置已保存' : '设置已保存，等待计量服务就绪');
    } else {
      const open = document.querySelector('dialog[open]');
      (open || document.body).append($('toast'));
      showToast(data.message);
    }
  }
}

$('tabs').onclick = e => {
  if (!e.target.dataset.tab) return;
  tab = e.target.dataset.tab;
  for(const btn of $('tabs').children) btn.classList.toggle('selected',btn.dataset.tab === tab);
  renderList();
};
$('search').oninput = renderList;
document.querySelectorAll('[data-sort]').forEach(btn => {
  const caption = btn.innerHTML;
  btn.dataset.caption = caption;
  btn.onclick = () => {
    ascending = order === btn.dataset.sort ? !ascending : btn.dataset.sort === 'name';
    order = btn.dataset.sort;
    document.querySelectorAll('[data-sort]').forEach(el => {
      el.classList.toggle('sorted',el === btn);
      el.innerHTML = el.dataset.caption + (el === btn ? (ascending?' ↑':' ↓') : '');
    });
    renderList();
  };
});

function choose(group,choice) {
  const el = $(group);
  el.dataset.choice = choice;
  for (const btn of el.children) {
    const on = Number(btn.dataset.value) === choice;
    btn.classList.toggle('active',on);
    btn.setAttribute('aria-pressed',String(on));
  }
  const speed = el.parentElement.querySelector('.capBox input');
  if (speed) {
    speed.parentElement.hidden = choice !== 1;
    speed.disabled = choice !== 1;
    speed.required = choice === 1;
  }
  if (group === 'speedChoice') {
    text('speedHint',choice === 0 ? '暂停上网会释放名额，设备仍保持 Wi-Fi 连接。' :
      choice === 1 ? '上传和下载合计，0 表示暂停。1 Mbps 约为 125 KB/s。' : '设备可使用当前可用带宽。');
  }
}
function speedLimit(input) {
  const choice = Number($(input + 'Choice').dataset.choice);
  return choice === 1 ? Math.round($(input).valueAsNumber * 1000) : choice;
}
for (const group of ['priorityChoice','speedChoice','newSpeedChoice']) {
  $(group).onclick = e => {
    if (!e.target.dataset.value) return;
    choose(group,Number(e.target.dataset.value));
    if (group === 'newSpeedChoice') renderSlotControls();
    $(group).parentElement.querySelector('.capBox input:enabled')?.select();
  };
}
function reservationLabel(status) {
  return {
    automatic:'自动分配', offline:'待连接', matched:'已匹配', renew:'待续租', unconfirmed:'待确认',
    conflict:'地址冲突', held:'暂不可分配', network:'等待热点网络', outside:'不在当前热点网段', invalid:'待检查'
  }[status];
}

function refreshAddress(d, refresh = false) {
  const on = $('fixedToggle').checked;
  const value = $('fixedIp').value.trim();
  if (!on || !value || value === d.fixedIp) addressPreview = null;
  else {
    if (addressPreview?.value !== value) addressPreview = {value, result:null};
    else if (!refresh) {
      renderAddress(d);
      return;
    }
    addressPreview.request = ++addressRequest;
    post('previewFixedIp',{key:d.key, fixedIp:value, request:addressPreview.request});
  }
  renderAddress(d);
}

function receiveAddressPreview(data) {
  if (!$('deviceDialog').open || !addressPreview || data.request !== addressPreview.request ||
    data.key !== editing || data.address !== $('fixedIp').value.trim() || !$('fixedToggle').checked) return;
  addressPreview.result = data;
  const d = state.devices.find(device => device.key === editing);
  if (d) renderAddress(d);
}

function renderAddress(d) {
  const on = $('fixedToggle').checked;
  const value = $('fixedIp').value.trim();
  const unchanged = value === d.fixedIp && !!value;
  const result = addressPreview?.result;
  const error = !on ? '' : !value ? '请输入完整的 IPv4 地址' : unchanged ? d.addressIssue : result?.issue;
  const status = !on ? '自动分配' : unchanged ? reservationLabel(d.fixedIpState) :
    !value ? '待输入' : result ? reservationLabel(result.state) || '待保存' : '正在检查';
  $('ipOptions').hidden = !on;
  $('fixedIp').disabled = !on;
  $('useCurrent').disabled = !d.currentIp;
  $('saveDevice').disabled = deviceSaveRequest !== null || (on && !unchanged && (!value || result?.reason !== 'None'));
  $('ipHint').classList.toggle('invalid',!!error);
  text('ipStatus',status);
  const needsRenewal = status === '待续租' || (status === '待保存' && value !== d.currentIp);
  text('ipHint',error || (status === '已匹配' ? '已确认设备正在使用固定 IP。' :
    needsRenewal && !state.live ? '等待驱动就绪后，重连热点或等待 DHCP 续租。' :
    needsRenewal ? '设备需自动获取 IP。重连热点或等待 DHCP 续租。' : ''));
}
function editAddress(useCurrent) {
  const d = state.devices.find(device => device.key === editing);
  if (!d) return;
  if (useCurrent && d.currentIp) $('fixedIp').value = d.currentIp;
  refreshAddress(d);
}
$('fixedToggle').onchange = () => {
  editAddress(false);
  if ($('fixedToggle').checked) $('fixedIp').select();
};
$('fixedIp').oninput = () => editAddress(false);
$('useCurrent').onclick = () => editAddress(true);
function updateDeviceUsage(d) {
  text('address',(d.ip || '无 IP') + '  ·  ' + d.mac);
  text('usedDown',amount(d.down)); text('usedUp',amount(d.up)); text('usedToday',amount(d.today));
}
function manage(key) {
  const d = state.devices.find(d => d.key === key);
  if (!d) return;
  editing = key;
  addressPreview = null;
  deviceSaveRequest = null;
  const type = deviceType(d);
  $('deviceIcon').className = 'tile ' + type;
  $('deviceIcon').innerHTML = icon(type);
  text('deviceTitle',d.name || nameOf(d));
  updateDeviceUsage(d);
  $('alias').value = d.alias;
  $('fixedToggle').checked = !!d.fixedIp;
  $('fixedIp').value = d.fixedIp || d.currentIp || '';
  refreshAddress(d);
  $('speed').value = d.limit > 0 ? d.limit/1000 : 5;
  choose('speedChoice',Math.sign(d.limit));
  choose('priorityChoice',d.priority);
  $('deviceDialog').showModal();
}
$('deviceForm').onsubmit = e => {
  e.preventDefault();
  const limit = speedLimit('speed');
  if ($('saveDevice').disabled) return;
  const fixedIp = $('fixedToggle').checked ? $('fixedIp').value.trim() : '';
  deviceSaveRequest = ++addressRequest;
  $('saveDevice').disabled = true;
  post('device',{key:editing,alias:$('alias').value.trim(),fixedIp,limit,
    priority:Number($('priorityChoice').dataset.choice),request:deviceSaveRequest});
};

function slotNumber() {
  return (slotDraft ?? state.slotSetting) || state.slotCapacity;
}

function slotEdit() {
  if (slotDraft === null) return {};
  if (slotDraft === 0) return { followCapacity: true };
  return { slots: slotDraft, followCapacity: false };
}

function startupEdit() {
  const changes = {};
  if (!startup) return changes;
  if (takeOver || $('autoHotspot').checked !== startup.autoHotspot)
    changes.autoHotspot = $('autoHotspot').checked;
  if ($('autoPanel').checked !== startup.autoPanel)
    changes.autoPanel = $('autoPanel').checked;
  return changes;
}

function receiveStartup(data) {
  if (!$('settingsDialog').open || data.request !== startupRequest) return;
  if (data.error) {
    text('startupStatus','无法读取登录设置 · ' + data.error);
    $('startupStatus').hidden = false;
    return;
  }
  startup = data;
  $('autoHotspot').checked = data.autoHotspot;
  $('autoPanel').checked = data.autoPanel;
  renderSlotControls();
}

function renderSlotControls() {
  const capacity = state.slotCapacity;
  const selected = slotNumber();
  const saving = slotSaveRequest !== null;
  const exceedsCapacity = slotDraft !== null && slotDraft > capacity;
  text('seats',selected || '—');
  $('minus').disabled = saving || !capacity || selected <= 1;
  $('plus').disabled = saving || !capacity || selected >= capacity;
  const offlineEdit = slotDraft === null &&
    (speedLimit('newSpeed') !== state.newDeviceLimit || Object.keys(startupEdit()).length > 0);
  $('saveSlots').disabled = saving || (!capacity && !offlineEdit) || exceedsCapacity;
  $('newDeviceSettings').disabled = saving;
  $('autoHotspot').disabled = $('autoPanel').disabled = saving || !startup;
  $('legacy').hidden = !startup?.legacy;
  if (startup?.legacy) {
    const enabled = $('autoHotspot').checked;
    $('takeOver').hidden = !enabled || takeOver;
    $('takeOver').disabled = saving;
    text('legacyHint',!enabled ? '保存时需授权停用旧热点任务。' :
      takeOver ? '保存时需授权停用旧任务，由 Harbor 接管。' : '当前由旧热点任务管理。');
  }
  const status = !capacity ? '等待热点容量就绪。' :
    exceedsCapacity ? '当前最多可设为 ' + capacity + ' 台，已保留未保存的名额。' :
    (slotDraft ?? state.slotSetting) === 0 ? '跟随热点容量。' : '固定名额。';
  text('slotHint',status + ' 高优先级设备先上网，同级按接入顺序排队。等待中的设备仍占用 Wi-Fi 连接位。');
}

function requestSlotPreview({keepPreview = false} = {}) {
  renderSlotControls();
  if (!keepPreview) {
    text('impact',state.slotCapacity ? '正在计算等待名单…' : '等待热点容量就绪');
    $('impact').classList.remove('caution');
  }
  slotPreviewRequest = ++slotRequest;
  post('previewSlots',{...slotEdit(), request:slotPreviewRequest});
}

function renderSlotPreview(data) {
  if (!$('settingsDialog').open || data.request !== slotPreviewRequest ||
      data.slotRevision !== state.slotRevision || !state.slotCapacity) return;
  const waiting = data.waiting.map(key => state.devices.find(d => d.key === key)).filter(Boolean);
  $('impact').classList.toggle('caution',!!waiting.length);
  const impact = '预计生效名额 ' + data.slots + ' · ' + (waiting.length ?
    '将等待名额 · ' + waiting.map(nameOf).join('、') : data.granted.length + ' 台设备可同时上网');
  if ($('impact').textContent !== impact) text('impact',impact);
}

function adjustSlots(step) {
  const selected = slotNumber() + step;
  slotDraft = selected === state.slotCapacity ? 0 : selected;
  requestSlotPreview();
}
$('settings').onclick = $('quota').onclick = () => {
  if (!state) return;
  slotDraft = null;
  slotSaveRequest = null;
  startup = null;
  takeOver = false;
  $('startupStatus').hidden = true;
  $('autoHotspot').checked = $('autoPanel').checked = false;
  $('newSpeed').value = state.newDeviceLimit > 0 ? state.newDeviceLimit / 1000 : 0.2;
  choose('newSpeedChoice',Math.sign(state.newDeviceLimit));
  $('settingsDialog').showModal();
  requestSlotPreview();
  post('readStartup',{request:++startupRequest});
};
$('autoHotspot').onchange = $('autoPanel').onchange = renderSlotControls;
$('newSpeed').oninput = renderSlotControls;
$('takeOver').onclick = () => {
  takeOver = true;
  renderSlotControls();
};
$('minus').onclick = () => adjustSlots(-1);
$('plus').onclick = () => adjustSlots(1);
$('settingsForm').onsubmit = e => {
  e.preventDefault();
  if ($('saveSlots').disabled) return;
  const changes = {...slotEdit(), ...startupEdit()};
  const limit = speedLimit('newSpeed');
  if (limit !== state.newDeviceLimit) changes.newDeviceLimit = limit;
  slotSaveRequest = ++slotRequest;
  renderSlotControls();
  post('slots',{...changes, request:slotSaveRequest});
};
$('windows').onclick = $('openSystem').onclick = () => post('settings');
$('retry').onclick = () => post('refresh');
$('quit').onclick = () => post('quit');
document.querySelectorAll('[data-close]').forEach(btn => btn.onclick = () => btn.closest('dialog').close());
document.querySelectorAll('dialog').forEach(dialog => {
  dialog.onclose = () => document.body.append($('toast'));
});
window.chrome.webview.addEventListener('message',e => {
  if (e.data.type === 'slotsPreview') renderSlotPreview(e.data);
  else if (e.data.type === 'startup') receiveStartup(e.data);
  else if (e.data.type === 'fixedIpPreview') receiveAddressPreview(e.data);
  else render(e.data);
});
