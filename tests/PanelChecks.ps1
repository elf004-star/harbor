param([string]$Browser = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe")

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$tempRoot = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName
$work = Join-Path $tempRoot ('HarborPanel-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null

$bridge = @'
const messages = [];
const bridge = new EventTarget();
bridge.postMessage = message => messages.push(message);
window.chrome.webview = bridge;
'@

$checks = @'
{
  const el = id => document.getElementById(id);
  const expect = (condition, message) => { if (!condition) throw new Error(message); };
  const send = data => bridge.dispatchEvent(new MessageEvent('message',{ data }));
  const devices = [1,2,3,4].map(key => ({
    key, name: 'Device ' + key, alias: '', ip: '', mac: String(key), online: true,
    last: 0, arrival: key, fixedIp: '', addressIssue: '', down: 0, up: 0, today: 0,
    rx: 0, tx: 0, limit: -1, priority: 1, state: 'pending'
  }));
  function snapshot(capacity, slotSetting, slotRevision, response = {}) {
    send({
      on: capacity > 0, capacity, slotCapacity: capacity, slotSetting, slotRevision,
      slots: Math.min(capacity,slotSetting || capacity), devices, newDeviceLimit: -1,
      live: false, sample: false, issue: '', time: 0, since: 0, message: '',
      ...response
    });
  }
  function take(action) {
    const message = messages.shift();
    expect(message?.action === action, 'Expected WebView2 request ' + action);
    return message;
  }
  function preview(request, slotRevision, slots, granted, waiting) {
    send({ type: 'slotsPreview', request: request.request, slotRevision, slots, granted, waiting });
  }
  function openSettings(autoHotspot = false, autoPanel = false, legacy = false) {
    el('settings').click();
    const preview = take('previewSlots');
    const {request} = take('readStartup');
    send({type:'startup', request, autoHotspot, autoPanel, legacy});
    return preview;
  }

  try {
    snapshot(0,3,0);
    openSettings();
    const newSpeed = el('newSpeed');
    const chooseLimit = value => el('newSpeedChoice').querySelector('[data-value="' + value + '"]').click();
    expect(el('newSpeedChoice').dataset.choice === '-1' && newSpeed.disabled, 'Expected unlimited for legacy settings');
    chooseLimit(1);
    expect(newSpeed.valueAsNumber === 0.2 && !newSpeed.disabled, 'Missing custom 0.2 Mbps default');
    el('saveSlots').click();
    const custom = take('slots');
    expect(custom.newDeviceLimit === 200 && !('slots' in custom), 'Offline limit did not save independently');
    snapshot(0,3,1,{slotSaveRequest:custom.request, newDeviceLimit:200, message:'\u5df2\u4fdd\u5b58'});
    openSettings();
    expect(newSpeed.valueAsNumber === 0.2 && !newSpeed.disabled, 'Saved limit not restored');
    newSpeed.value = '0.375';
    newSpeed.dispatchEvent(new Event('input'));
    snapshot(0,3,2,{newDeviceLimit:200});
    take('previewSlots');
    el('saveSlots').click();
    const edited = take('slots');
    expect(edited.newDeviceLimit === 375, 'Refresh replaced the custom limit draft');
    snapshot(0,3,2,{slotSaveRequest:edited.request, newDeviceLimit:200, message:'Save failed'});
    expect(newSpeed.valueAsNumber === 0.375 && !el('saveSlots').disabled, 'Save failure lost the custom limit');
    newSpeed.value = '-1';
    el('saveSlots').click();
    expect(messages.length === 0, 'Invalid custom limit submitted');
    chooseLimit(0);
    el('saveSlots').click();
    const pause = take('slots');
    expect(pause.newDeviceLimit === 0, 'Pause did not disable the invalid input');
    snapshot(0,3,3,{slotSaveRequest:pause.request, newDeviceLimit:0, message:'\u5df2\u4fdd\u5b58'});
    openSettings();
    expect(el('newSpeedChoice').dataset.choice === '0', 'Saved pause not restored');
    chooseLimit(-1);
    el('saveSlots').click();
    const unlimited = take('slots');
    expect(unlimited.newDeviceLimit === -1, 'Unlimited did not clear the pause');
    snapshot(0,3,4,{slotSaveRequest:unlimited.request, message:'\u5df2\u4fdd\u5b58'});

    snapshot(8,0,0);
    preview(openSettings(),0,8,[1,2,3,4],[]);
    const initialImpact = el('impact').textContent;
    expect(initialImpact.includes('8') && initialImpact.includes('4'), 'Missing initial quota preview');
    snapshot(8,0,1,{devices:devices.slice(0,3)});
    expect(el('impact').textContent === initialImpact, 'Refresh interrupted the eight-slot preview');
    preview(take('previewSlots'),1,8,[1,2,3],[]);
    expect(el('impact').textContent.includes('3'), 'Refresh did not update the granted count');
    el('settingsDialog').close();

    snapshot(0,3,0);
    openSettings(true,false,true);
    expect(el('autoHotspot').checked && !el('legacy').hidden, 'Existing watchdog was not shown');
    el('autoPanel').click();
    el('saveSlots').click();
    const panelOnly = take('slots');
    expect(panelOnly.autoPanel && !('autoHotspot' in panelOnly) && !('slots' in panelOnly) && !('newDeviceLimit' in panelOnly),
      'Panel startup changed quota or migrated the existing task');
    snapshot(0,3,0,{slotSaveRequest:panelOnly.request, message:'\u5df2\u4fdd\u5b58'});
    openSettings(true,true,true);
    el('takeOver').click();
    el('saveSlots').click();
    const migrate = take('slots');
    expect(migrate.autoHotspot === true && !('autoPanel' in migrate), 'Missing explicit watchdog migration');
    snapshot(0,3,0,{slotSaveRequest:migrate.request, message:'cancelled'});
    expect(el('settingsDialog').open && !el('saveSlots').disabled, 'Migration could not be retried');
    el('autoHotspot').click();
    el('saveSlots').click();
    const disable = take('slots');
    expect(disable.autoHotspot === false, 'Turning off the legacy task was ignored');
    snapshot(0,3,0,{slotSaveRequest:disable.request, message:'\u5df2\u4fdd\u5b58'});
    openSettings(false,true);
    el('autoHotspot').click();
    el('autoPanel').click();
    snapshot(0,3,1);
    take('previewSlots');
    el('saveSlots').click();
    const both = take('slots');
    expect(both.autoHotspot === true && both.autoPanel === false, 'Refresh replaced startup drafts');
    snapshot(0,3,1,{slotSaveRequest:both.request, message:'\u5df2\u4fdd\u5b58'});

    snapshot(8,3,0);
    const older = openSettings();
    preview(older,0,3,[1,2,3],[4]);
    expect(el('impact').textContent.includes('Device 4'), 'Preview did not name the waiting device');
    snapshot(8,3,1);
    expect(el('impact').classList.contains('caution') && el('impact').textContent.includes('Device 4'),
      'Refresh cleared the waiting list warning');
    preview(take('previewSlots'),1,3,[1,2,3],[4]);
    el('plus').click();
    expect(!el('impact').classList.contains('caution') && !el('impact').textContent.includes('Device 4'),
      'Changing the quota retained a stale warning');
    const current = take('previewSlots');
    expect(current.slots === 4, 'Preview used a different draft');
    preview(current,1,4,[1,2,3,4],[]);
    const impact = el('impact').textContent;
    expect(impact.includes('4'), 'Current preview was not shown');
    preview(older,1,3,[1,2,3],[4]);
    expect(el('impact').textContent === impact, 'Old draft response replaced the current preview');

    snapshot(8,3,2);
    const refreshed = take('previewSlots');
    expect(el('impact').textContent === impact, 'Refresh interrupted the draft preview');
    preview(refreshed,2,4,[1,2,3,4],[]);
    const latestImpact = el('impact').textContent;
    preview(refreshed,1,3,[1,2,3],[4]);
    expect(el('impact').textContent === latestImpact, 'Old state response replaced the current preview');

    el('plus').click();
    const draft = take('previewSlots');
    expect(draft.slots === 5 && draft.followCapacity === false, 'Manually setting five should be fixed');
    snapshot(4,3,3);
    const reduced = take('previewSlots');
    expect(reduced.slots === 5 && el('seats').textContent === '5', 'Capacity change overwrote the draft');
    preview(reduced,3,4,[1,2,3,4],[]);
    expect(el('impact').textContent.includes('4'), 'Preview ignored reduced capacity');
    expect(el('slotHint').textContent.includes('4') && el('saveSlots').disabled, 'Over-limit draft can be submitted');
    el('saveSlots').click();
    expect(messages.length === 0, 'Disabled save submitted an invalid draft');

    snapshot(0,3,4);
    expect(take('previewSlots').slots === 5 && el('saveSlots').disabled, 'Unavailable capacity discarded the draft');
    snapshot(8,3,5);
    expect(take('previewSlots').slots === 5 && !el('saveSlots').disabled, 'Capacity recovery did not restore the draft');
    el('saveSlots').click();
    const save = take('slots');
    expect(save.slots === 5 && save.followCapacity === false, 'Save did not send the original draft');
    snapshot(4,3,6,{ slotSaveRequest: save.request, message: 'Save failed: capacity is now four' });
    expect(take('previewSlots').slots === 5, 'Failed save lost the draft in the next preview');
    expect(el('settingsDialog').open && el('seats').textContent === '5' && el('saveSlots').disabled &&
      el('toast').textContent.includes('capacity is now four'), 'Failed save did not preserve the dialog and show feedback');

    el('settingsDialog').close();
    snapshot(4,6,7);
    const unchanged = openSettings();
    expect(!('slots' in unchanged) && !('followCapacity' in unchanged), 'Unedited preview changed the saved quota');
    el('saveSlots').click();
    const saveUnchanged = take('slots');
    expect(!('slots' in saveUnchanged) && !('followCapacity' in saveUnchanged), 'Unedited save replaced the saved quota');
    snapshot(4,6,8,{ slotSaveRequest: saveUnchanged.request, message: '\u5df2\u4fdd\u5b58' });
    expect(!el('settingsDialog').open, 'Successful save did not close the settings dialog');

    snapshot(4,3,9);
    openSettings();
    el('plus').click();
    const follow = take('previewSlots');
    expect(follow.followCapacity === true && !('slots' in follow), 'Choosing the capacity limit did not select follow mode');
    snapshot(8,3,10);
    expect(take('previewSlots').followCapacity === true && el('seats').textContent === '8', 'Follow draft did not grow with capacity');

    el('settingsDialog').close();
    el('devices').firstElementChild.click();
    el('fixedToggle').click();
    const candidate = el('fixedIp');
    const typeAddress = value => {
      candidate.value = value;
      candidate.dispatchEvent(new Event('input'));
      return take('previewFixedIp');
    };
    const previousIp = typeAddress('192.0.2.10');
    const currentIp = typeAddress('192.0.2.11');
    const ipReply = (draft, reason, message) => send({
      type: 'fixedIpPreview', request: draft.request, key: draft.key, address: draft.fixedIp,
      reason, issue: message
    });
    ipReply(currentIp, 'None', '');
    ipReply(previousIp, 'Reserved', 'Another device reserved the previous address');
    expect(!el('saveDevice').disabled && !el('ipHint').textContent.includes('previous address'),
      'A stale preflight reply overwrote the current address result');
    el('alias').value = 'Keep editing';
    el('saveDevice').click();
    const deviceSave = take('device');
    expect(deviceSave.fixedIp === '192.0.2.11', 'Save did not send the preflighted address');
    snapshot(8,3,10,{ deviceSaveRequest: deviceSave.request, message: 'Save failed: address already offered' });
    expect(el('deviceDialog').open && candidate.value === '192.0.2.11' && el('alias').value === 'Keep editing' &&
      el('toast').textContent.includes('already offered'), 'Failed save lost the device draft or its failure message');

    document.documentElement.dataset.harborChecks = 'passed';
  } catch (error) {
    document.documentElement.dataset.harborChecksError = error.message;
  }
}
'@

try {
    $html = [IO.File]::ReadAllText((Join-Path $root 'src\index.html'))
    $style = [IO.File]::ReadAllText((Join-Path $root 'src\style.css'))
    $panel = [IO.File]::ReadAllText((Join-Path $root 'src\panel.js'))
    $page = Join-Path $work 'checks.html'
    $html = $html.Replace('/*STYLE*/', $style).Replace('/*SCRIPT*/', "$bridge`n$panel`n$checks")
    [IO.File]::WriteAllText($page, $html, [Text.UTF8Encoding]::new($false))
    $output = Join-Path $work 'dom.txt'
    $errors = Join-Path $work 'browser.txt'
    $profile = Join-Path $work 'profile'
    $url = ([Uri]$page).AbsoluteUri
    $arguments = @('--headless=new','--disable-background-networking','--disable-gpu','--no-first-run',
        ('"--user-data-dir=' + $profile + '"'), '--dump-dom', $url)
    $process = Start-Process -FilePath $Browser -ArgumentList $arguments -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $output -RedirectStandardError $errors
    if (!$process.WaitForExit(30000)) {
        $process.Kill()
        throw 'Panel checks timed out'
    }
    $dom = Get-Content -LiteralPath $output -Raw -Encoding UTF8
    if ($process.ExitCode -ne 0) { throw (Get-Content -LiteralPath $errors -Raw -Encoding UTF8) }
    if ($dom -notmatch 'data-harbor-checks="passed"') {
        if ($dom -match 'data-harbor-checks-error="([^"]*)"') { throw $Matches[1] }
        throw 'Panel checks did not run'
    }
    Write-Output 'Panel WebView2 message checks passed'
}
finally {
    $target = Get-Item -LiteralPath $work
    if ($target.Parent.FullName -eq $tempRoot -and !$target.LinkType -and $target.Name -like 'HarborPanel-*') {
        Remove-Item -LiteralPath $target.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
}
