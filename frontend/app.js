const $ = selector => document.querySelector(selector);
const elements = {
  apiBase: $('#apiBase'), apiKey: $('#apiKey'), autoRefresh: $('#autoRefresh'), refreshButton: $('#refreshButton'), saveButton: $('#saveButton'), message: $('#message'),
  connectionDot: $('#connectionDot'), connectionText: $('#connectionText'), bridgeCount: $('#bridgeCount'), linkageCount: $('#linkageCount'), flightWindowCount: $('#flightWindowCount'), remoteStopCount: $('#remoteStopCount'),
  lastUpdated: $('#lastUpdated'), emptyState: $('#emptyState'), bridgeTable: $('#bridgeTable'), bridgeRows: $('#bridgeRows'), startBeforeMinutes: $('#startBeforeMinutes'), stopAfterMinutes: $('#stopAfterMinutes'),
  saveLinkageSettings: $('#saveLinkageSettings'), enableAllButton: $('#enableAllButton'), disableAllButton: $('#disableAllButton'), allLinkageStatus: $('#allLinkageStatus'), flightDataSource: $('#flightDataSource'),
  enableAutoRestartButton: $('#enableAutoRestartButton'), disableAutoRestartButton: $('#disableAutoRestartButton'), autoRestartStatus: $('#autoRestartStatus'),
  flightTabCount: $('#flightTabCount'), standFilter: $('#standFilter'), clearStandFilter: $('#clearStandFilter'), flightRows: $('#flightRows'), flightTable: $('#flightTable'), flightEmptyState: $('#flightEmptyState'), flightListSource: $('#flightListSource'),
  flightPagination: $('#flightPagination'), previousFlightPage: $('#previousFlightPage'), nextFlightPage: $('#nextFlightPage'), flightPageInfo: $('#flightPageInfo'),
  bridgesView: $('#bridgesView'), flightsView: $('#flightsView'), runtimeView: $('#runtimeView'), runtimeRows: $('#runtimeRows'), runtimeTable: $('#runtimeTable'), runtimeEmptyState: $('#runtimeEmptyState'),
  confirmDialog: $('#confirmDialog'), confirmTitle: $('#confirmTitle'), confirmMessage: $('#confirmMessage')
};

let refreshInProgress = false;
let flightRefreshInProgress = false;
let pendingAction = null;
let linkageSettingsDirty = false;
let currentView = 'bridges';
let bridges = [];
let flights = [];
let flightPage = { Total: 0, Page: 1, PageSize: 50, Items: [] };
let linkage = { Settings: {}, Bridges: [], DataSource: '' };
let restarts = { AutomaticEnabled: false, LatestRecords: [] };
let runtimeStatistics = [];

function normalizedBase() { return elements.apiBase.value.trim().replace(/\/+$/, ''); }
function showMessage(text, type = '') { elements.message.textContent = text; elements.message.className = `message ${type}`.trim(); }
function setConnection(state, text) { elements.connectionDot.className = `dot dot-${state}`; elements.connectionText.textContent = text; }
function requestHeaders() { return { 'X-Api-Key': elements.apiKey.value.trim() }; }

async function apiRequest(path, options = {}) {
  const response = await fetch(`${normalizedBase()}${path}`, { ...options, headers: { ...requestHeaders(), ...(options.headers || {}) } });
  const text = await response.text();
  let payload;
  try { payload = text ? JSON.parse(text) : null; } catch { payload = { Message: text }; }
  if (!response.ok) throw new Error(payload?.Message || payload?.message || `HTTP ${response.status}`);
  return payload;
}

function badge(text, className) { const node = document.createElement('span'); node.className = `badge ${className}`; node.textContent = text; return node; }
function button(label, className, action) { const node = document.createElement('button'); node.type = 'button'; node.className = `button ${className}`; node.textContent = label; node.addEventListener('click', action); return node; }
function linkageStateFor(bridgeId) { return (linkage.Bridges || []).find(x => String(x.BridgeId).toLowerCase() === String(bridgeId).toLowerCase()); }
function parseServerDate(value) { if (!value) return null; const match = /^\/Date\((-?\d+)/.exec(value); return match ? new Date(Number(match[1])) : new Date(value); }
function formatTime(value) { const date = parseServerDate(value); if (!date || Number.isNaN(date.getTime())) return '—'; return date.toLocaleString('zh-CN', { hour12: false, month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit' }); }
function formatShortTime(value) { const date = parseServerDate(value); if (!date || Number.isNaN(date.getTime())) return '无'; return date.toLocaleString('zh-CN', { hour12: false, month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' }); }
function isDeparture(flight) { return String(flight.Direction || '').toUpperCase() === 'D'; }
function scheduledTime(flight) { return isDeparture(flight) ? flight.ScheduledDepartureUtc : flight.ScheduledArrivalUtc; }
function estimatedTime(flight) { return isDeparture(flight) ? flight.EstimatedDepartureUtc : flight.EstimatedArrivalUtc; }
function deviationMinutes(flight) { return Math.round((parseServerDate(estimatedTime(flight)) - parseServerDate(scheduledTime(flight))) / 60000); }
function formatDuration(seconds) {
  const totalMinutes = Math.max(0, Math.floor(Number(seconds || 0) / 60));
  const hours = Math.floor(totalMinutes / 60), minutes = totalMinutes % 60;
  return `${hours}小时${minutes}分钟`;
}

function renderBridges() {
  elements.bridgeRows.replaceChildren();
  elements.emptyState.hidden = bridges.length > 0;
  elements.bridgeTable.hidden = bridges.length === 0;
  for (const bridge of bridges) {
    const id = String(bridge.BridgeId ?? '—');
    const auto = linkageStateFor(id) || { StandId: id.replace(/[A-Za-z]+$/, ''), Enabled: false, ShouldRun: false, AutomationStatus: '未启用' };
    const online = bridge.Online !== false;
    const row = document.createElement('tr'); row.classList.toggle('bridge-offline', !online);
    const cells = Array.from({ length: 8 }, () => document.createElement('td'));
    const idBlock = document.createElement('div'); idBlock.className = 'bridge-id';
    const idStrong = document.createElement('strong'); idStrong.textContent = id;
    const standSmall = document.createElement('small'); standSmall.textContent = `机位 ${bridge.StandId || auto.StandId}`;
    idBlock.append(idStrong, standSmall); cells[0].append(idBlock);
    const restartLabel = bridge.RestartStatus === 'restarting' ? '重启中' : bridge.RestartStatus === 'timeout' ? '重启超时' : `最近重启 ${formatShortTime(bridge.LastRestartUtc)}`;
    const connection = document.createElement('div'); connection.className = 'bridge-connection';
    connection.append(badge(!online ? '离线' : bridge.IoConnected ? '在线 · IO正常' : '在线 · IO异常', !online ? 'badge-off' : bridge.IoConnected ? 'badge-on' : 'badge-cut'));
    const transportMeta = document.createElement('small'); transportMeta.textContent = bridge.TransportMethod || '—';
    const restartMeta = document.createElement('small'); restartMeta.className = bridge.RestartStatus === 'timeout' ? 'restart-time restart-time-error' : 'restart-time'; restartMeta.textContent = restartLabel; restartMeta.title = bridge.RestartMessage || restartLabel;
    connection.append(transportMeta, restartMeta); cells[1].append(connection);
    cells[2].append(badge(!online ? '—' : bridge.BridgeRunning ? '运行' : '停止', bridge.BridgeRunning && online ? 'badge-on' : 'badge-off'));
    cells[3].append(badge(!online ? '—' : bridge.Do1RemoteStart ? '闭合' : '断开', bridge.Do1RemoteStart && online ? 'badge-on' : 'badge-off'));
    cells[4].append(badge(!online ? '—' : bridge.Do2CutOriginal ? '已切断' : '未切断', bridge.Do2CutOriginal && online ? 'badge-cut' : 'badge-off'));
    cells[5].append(badge(auto.Enabled ? '已开启' : '已关闭', auto.Enabled ? 'badge-on' : 'badge-off'));
    const autoText = document.createElement('div'); autoText.className = 'automation-status';
    autoText.textContent = auto.AutomationStatus || '等待调度';
    if (auto.LastError) { const error = document.createElement('small'); error.className = 'inline-error'; error.textContent = auto.LastError; autoText.append(error); }
    cells[6].append(autoText);
    const actionContainer = document.createElement('div'); actionContainer.className = 'actions actions-wrap';
    const startButton = button('远程开启', 'button-start', () => confirmApiAction('远程开启', `确认对登机桥 ${id} 执行远程开启吗？`, `/api/bridges/${encodeURIComponent(id)}/air-conditioner/start`));
    const stopButton = button('远程关闭', 'button-stop', () => confirmApiAction('远程关闭', `确认对登机桥 ${id} 执行远程关闭吗？`, `/api/bridges/${encodeURIComponent(id)}/air-conditioner/stop`));
    const releaseButton = button('释放', 'button-release', () => confirmApiAction('释放联动', `确认释放登机桥 ${id} 的远程控制吗？`, `/api/bridges/${encodeURIComponent(id)}/air-conditioner/release`));
    const restartButton = button('重启 IO', 'button-restart', () => confirmApiAction('重启 IO 控制器', `确认重启登机桥 ${id} 的 IO 控制器吗？服务器将再次检查该机位已处于出港后无飞机空闲时段。`, `/api/bridges/${encodeURIComponent(id)}/restart`));
    startButton.disabled = stopButton.disabled = releaseButton.disabled = !online;
    restartButton.disabled = !online || !bridge.IoConnected || bridge.RestartStatus === 'restarting';
    actionContainer.append(
      startButton, stopButton, releaseButton,
      button(auto.Enabled ? '关闭联动' : '开启联动', auto.Enabled ? 'button-secondary' : 'button-flight', () => confirmApiAction(auto.Enabled ? '关闭航班联动' : '开启航班联动', `确认${auto.Enabled ? '关闭' : '开启'}登机桥 ${id} 的航班联动自动启停吗？`, `/api/bridges/${encodeURIComponent(id)}/flight-linkage/${auto.Enabled ? 'disable' : 'enable'}`)),
      restartButton,
      button('查看航班', 'button-link', () => showFlights(auto.StandId))
    );
    cells[7].append(actionContainer);
    row.append(...cells); elements.bridgeRows.append(row);
  }
  elements.bridgeCount.textContent = bridges.length;
  elements.linkageCount.textContent = (linkage.Bridges || []).filter(x => x.Enabled).length;
  elements.flightWindowCount.textContent = (linkage.Bridges || []).filter(x => x.Enabled && x.ShouldRun).length;
  elements.remoteStopCount.textContent = bridges.filter(x => x.Online !== false && x.Do2CutOriginal).length;
}

function renderFlightFilter() {
  const current = elements.standFilter.value;
  const stands = [...new Set((linkage.Bridges || []).map(x => x.StandId).filter(Boolean))].sort();
  elements.standFilter.replaceChildren(new Option('全部机位', ''));
  for (const stand of stands) elements.standFilter.add(new Option(stand, stand));
  if (stands.includes(current)) elements.standFilter.value = current;
}

function renderFlights() {
  const visible = flights;
  elements.flightRows.replaceChildren();
  for (const flight of visible) {
    const row = document.createElement('tr');
    const direction = isDeparture(flight) ? '出港' : '进港';
    const values = [flight.FlightNumber, direction, flight.StandId, `${flight.Origin} → ${flight.Destination}`, flight.EstimatedFlightMinutes > 0 ? `${flight.EstimatedFlightMinutes} 分钟` : '—', formatTime(scheduledTime(flight)), formatTime(estimatedTime(flight))];
    for (const value of values) { const cell = document.createElement('td'); cell.textContent = value ?? '—'; row.append(cell); }
    const offset = deviationMinutes(flight); const deviation = document.createElement('td'); deviation.append(badge(offset === 0 ? '准点' : `${offset > 0 ? '+' : ''}${offset} 分钟`, offset > 3 ? 'badge-cut' : 'badge-off')); row.append(deviation);
    const status = document.createElement('td'); status.append(badge(flight.Status || (isDeparture(flight) ? '预计起飞' : '预计到达'), flight.Status === '已到达' || flight.Status === '已起飞' ? 'badge-off' : 'badge-on')); row.append(status);
    const updated = document.createElement('td'); updated.textContent = formatTime(flight.UpdatedUtc); row.append(updated);
    elements.flightRows.append(row);
  }
  elements.flightTable.hidden = visible.length === 0;
  elements.flightEmptyState.hidden = visible.length !== 0;
  const totalPages = Math.max(1, Math.ceil((flightPage.Total || 0) / (flightPage.PageSize || 50)));
  elements.flightPagination.hidden = flightPage.Total <= flightPage.PageSize;
  elements.flightPageInfo.textContent = `第 ${flightPage.Page || 1} / ${totalPages} 页，共 ${flightPage.Total || 0} 条`;
  elements.previousFlightPage.disabled = (flightPage.Page || 1) <= 1;
  elements.nextFlightPage.disabled = (flightPage.Page || 1) >= totalPages;
  elements.flightTabCount.textContent = flightPage.Total || linkage.FlightCount || 0;
}

function renderRuntimeStatistics() {
  elements.runtimeRows.replaceChildren();
  elements.runtimeTable.hidden = runtimeStatistics.length === 0;
  elements.runtimeEmptyState.hidden = runtimeStatistics.length !== 0;
  for (const item of runtimeStatistics) {
    const row = document.createElement('tr');
    const id = document.createElement('td');
    const idBlock = document.createElement('div'); idBlock.className = 'bridge-id';
    const strong = document.createElement('strong'); strong.textContent = item.BridgeId || '—';
    const small = document.createElement('small'); small.textContent = `机位 ${item.StandId || '—'}`;
    idBlock.append(strong, small); id.append(idBlock); row.append(id);
    const statusText = item.IsSaving ? '运行中 · 空调已关闭' : item.IsRunning ? '运行中' : '已停止';
    const status = document.createElement('td'); status.append(badge(statusText, item.IsSaving ? 'badge-cut' : item.IsRunning ? 'badge-on' : 'badge-off')); row.append(status);
    const values = [
      item.IsRunning ? formatDuration(item.CurrentRunDurationSeconds) : '—',
      item.IsSaving ? formatDuration(item.CurrentSavingDurationSeconds) : '—',
      formatDuration(item.MonthDurationSeconds), formatDuration(item.MonthSavedDurationSeconds), `${item.MonthRunCount || 0} 次`,
      formatDuration(item.YearDurationSeconds), formatDuration(item.YearSavedDurationSeconds), `${item.YearRunCount || 0} 次`
    ];
    for (const value of values) { const cell = document.createElement('td'); cell.textContent = value; row.append(cell); }
    elements.runtimeRows.append(row);
  }
}

function renderLinkage() {
  const settings = linkage.Settings || {};
  if (!linkageSettingsDirty) {
    elements.startBeforeMinutes.value = settings.StartBeforeMinutes ?? 15;
    elements.stopAfterMinutes.value = settings.StopAfterMinutes ?? 20;
  }
  elements.allLinkageStatus.textContent = settings.AllEnabled ? '所有在线桥已启用' : '未全部启用';
  elements.allLinkageStatus.className = `badge ${settings.AllEnabled ? 'badge-on' : 'badge-off'}`;
  elements.autoRestartStatus.textContent = restarts.AutomaticEnabled ? `自动重启已开启（${restarts.IntervalHours || 24}小时）` : '自动重启已关闭';
  elements.autoRestartStatus.className = `badge ${restarts.AutomaticEnabled ? 'badge-on' : 'badge-off'}`;
  elements.flightDataSource.textContent = linkage.DataSource || '—'; elements.flightListSource.textContent = linkage.DataSource || '—';
}

async function refresh() {
  if (refreshInProgress) return;
  if (!normalizedBase()) { showMessage('请输入 Server API 地址。', 'error'); return; }
  if (!elements.apiKey.value.trim()) { showMessage('请输入 API Key 后再刷新。', 'error'); return; }
  refreshInProgress = true; elements.refreshButton.disabled = true;
  try {
    [bridges, linkage, restarts, runtimeStatistics] = await Promise.all([apiRequest('/api/bridges'), apiRequest('/api/flight-linkage'), apiRequest('/api/restarts'), apiRequest('/api/runtime-statistics')]);
    renderLinkage(); renderBridges(); renderFlightFilter(); renderRuntimeStatistics();
    if (!flightPage.Total) elements.flightTabCount.textContent = linkage.FlightCount || 0;
    elements.lastUpdated.textContent = `最后刷新：${new Date().toLocaleTimeString('zh-CN', { hour12: false })}`;
    setConnection('online', '服务器已连接'); showMessage(`刷新成功：${bridges.length} 台工控机，调度缓存 ${linkage.FlightCount || 0} 个航班。`, 'success');
  } catch (error) { setConnection('error', '连接异常'); showMessage(`刷新失败：${error.message}`, 'error'); }
  finally { refreshInProgress = false; elements.refreshButton.disabled = false; }
}

async function refreshFlights(page = flightPage.Page || 1) {
  if (flightRefreshInProgress || currentView !== 'flights' || document.hidden) return;
  if (!normalizedBase() || !elements.apiKey.value.trim()) return;
  flightRefreshInProgress = true;
  try {
    const stand = elements.standFilter.value;
    const query = new URLSearchParams({ page: String(page), pageSize: String(flightPage.PageSize || 50) });
    if (stand) query.set('stand', stand);
    flightPage = await apiRequest(`/api/flights?${query.toString()}`);
    flights = flightPage.Items || [];
    renderFlights();
    elements.flightListSource.textContent = flightPage.DataSource || linkage.DataSource || '—';
  } catch (error) { showMessage(`航班刷新失败：${error.message}`, 'error'); }
  finally { flightRefreshInProgress = false; }
}

function refreshVisibleData() {
  refresh();
  if (currentView === 'flights') refreshFlights();
}

function confirmApiAction(title, message, path) {
  pendingAction = { isRestart: /\/restart$/.test(path), run: async () => { await apiRequest(path, { method: 'POST' }); await refresh(); } };
  const cancelButton = elements.confirmDialog.querySelector('[value="cancel"]');
  const confirmButton = elements.confirmDialog.querySelector('[value="confirm"]');
  cancelButton.hidden = false; confirmButton.textContent = '确认执行'; confirmButton.className = 'button button-danger';
  elements.confirmTitle.textContent = title; elements.confirmMessage.textContent = message; elements.confirmDialog.showModal();
}

function showNotice(title, message) {
  pendingAction = null;
  const cancelButton = elements.confirmDialog.querySelector('[value="cancel"]');
  const confirmButton = elements.confirmDialog.querySelector('[value="confirm"]');
  cancelButton.hidden = true; confirmButton.textContent = '我知道了'; confirmButton.className = 'button button-primary';
  elements.confirmTitle.textContent = title;
  elements.confirmMessage.textContent = message;
  if (!elements.confirmDialog.open) elements.confirmDialog.showModal();
}

async function executePendingAction() {
  if (!pendingAction) return; const action = pendingAction; pendingAction = null;
  try { await action.run(); showMessage('操作成功。', 'success'); }
  catch (error) {
    showMessage(`操作失败：${error.message}`, 'error');
    if (action.isRestart) showNotice('禁止重启 IO 控制器', `当前状态：${error.message}\n\n本次未执行远程重启。`);
  }
}

function switchView(name) {
  currentView = name;
  const flightsVisible = name === 'flights';
  const runtimeVisible = name === 'runtime';
  elements.bridgesView.hidden = flightsVisible || runtimeVisible;
  elements.flightsView.hidden = !flightsVisible;
  elements.runtimeView.hidden = !runtimeVisible;
  document.querySelectorAll('.view-tab').forEach(tab => tab.classList.toggle('active', tab.dataset.view === name));
  if (flightsVisible) refreshFlights();
}
function showFlights(standId) { elements.standFilter.value = standId || ''; flightPage.Page = 1; switchView('flights'); document.querySelector('#flightsTitle').scrollIntoView({ behavior: 'smooth', block: 'start' }); }

async function saveLinkageSettings() {
  const start = Number(elements.startBeforeMinutes.value), stop = Number(elements.stopAfterMinutes.value);
  if (!Number.isInteger(start) || start < 0 || start > 240 || !Number.isInteger(stop) || stop < 0 || stop > 240) { showMessage('联动分钟数必须是 0–240 的整数。', 'error'); return; }
  try { await apiRequest('/api/flight-linkage/settings', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ StartBeforeMinutes: start, StopAfterMinutes: stop }) }); linkageSettingsDirty = false; await refresh(); showMessage('航班联动时间已保存。', 'success'); }
  catch (error) { showMessage(`保存失败：${error.message}`, 'error'); }
}

function saveConnectionSettings() {
  localStorage.setItem('t2.apiBase', normalizedBase()); sessionStorage.setItem('t2.apiKey', elements.apiKey.value); localStorage.setItem('t2.autoRefresh', String(elements.autoRefresh.checked));
  showMessage('连接设置已保存；API Key 会在关闭本标签页后清除。', 'success'); refreshVisibleData();
}
function restoreSettings() { elements.apiBase.value = localStorage.getItem('t2.apiBase') || elements.apiBase.value; elements.apiKey.value = sessionStorage.getItem('t2.apiKey') || ''; const saved = localStorage.getItem('t2.autoRefresh'); if (saved !== null) elements.autoRefresh.checked = saved === 'true'; }

elements.refreshButton.addEventListener('click', refreshVisibleData); elements.saveButton.addEventListener('click', saveConnectionSettings); elements.apiKey.addEventListener('keydown', event => { if (event.key === 'Enter') refreshVisibleData(); });
elements.startBeforeMinutes.addEventListener('input', () => { linkageSettingsDirty = true; }); elements.stopAfterMinutes.addEventListener('input', () => { linkageSettingsDirty = true; });
elements.saveLinkageSettings.addEventListener('click', saveLinkageSettings); elements.enableAllButton.addEventListener('click', () => confirmApiAction('一键开启所有桥', '确认开启所有当前在线登机桥的航班联动自动启停吗？', '/api/flight-linkage/all/enable'));
elements.disableAllButton.addEventListener('click', () => confirmApiAction('一键关闭所有桥', '确认关闭所有当前在线登机桥的航班联动并释放远程控制吗？', '/api/flight-linkage/all/disable'));
elements.enableAutoRestartButton.addEventListener('click', () => confirmApiAction('开启全部自动重启', '确认开启全部桥 IO 控制器的 24 小时自动重启吗？只会在出港后无飞机空闲时段执行。', '/api/restarts/automatic/enable'));
elements.disableAutoRestartButton.addEventListener('click', () => confirmApiAction('关闭全部自动重启', '确认关闭全部桥 IO 控制器的自动重启吗？', '/api/restarts/automatic/disable'));
elements.standFilter.addEventListener('change', () => { flightPage.Page = 1; refreshFlights(1); }); elements.clearStandFilter.addEventListener('click', () => { elements.standFilter.value = ''; flightPage.Page = 1; refreshFlights(1); });
elements.previousFlightPage.addEventListener('click', () => refreshFlights(Math.max(1, flightPage.Page - 1)));
elements.nextFlightPage.addEventListener('click', () => refreshFlights(flightPage.Page + 1));
document.querySelectorAll('.view-tab').forEach(tab => tab.addEventListener('click', () => switchView(tab.dataset.view)));
elements.confirmDialog.addEventListener('close', () => { if (elements.confirmDialog.returnValue === 'confirm') executePendingAction(); else pendingAction = null; });

restoreSettings(); if (elements.apiKey.value) refresh();
setInterval(() => { if (!document.hidden && elements.autoRefresh.checked && elements.apiKey.value.trim()) refresh(); }, 3000);
setInterval(() => { if (!document.hidden && elements.autoRefresh.checked && elements.apiKey.value.trim() && currentView === 'flights') refreshFlights(); }, 30000);
document.addEventListener('visibilitychange', () => { if (!document.hidden && elements.autoRefresh.checked && elements.apiKey.value.trim()) refreshVisibleData(); });
