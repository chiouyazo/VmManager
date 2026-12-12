import Guacamole from '/guac/lib/guacamole-common.esm.min.js';

const container = document.getElementById('display');
const statusElement = document.getElementById('status');
const reloadButton = document.getElementById('reload');
const pageParams = new URLSearchParams(location.search);
const joinToken = pageParams.get('join');
const states = Guacamole.Client.State;
const MAX_RECONNECTS = 5;

document.getElementById('title').textContent = joinToken
  ? 'Shared session'
  : (pageParams.get('vm') || location.hostname.split('.')[0]) + (pageParams.has('profile') ? ' / ' + pageParams.get('profile') : '');

if (joinToken) {
  for (const id of ['share-view', 'share-control']) {
    document.getElementById(id).remove();
  }
}

function setStatus(text, kind) {
  statusElement.textContent = text;
  statusElement.className = kind || '';
}

let client = null;
let tunnel = null;
let failed = false;
let everConnected = false;
let reconnects = 0;
let reconnectTimer = 0;
let mouse = null;
let filesystem = null;

const sink = document.createElement('textarea');
sink.setAttribute('aria-hidden', 'true');
sink.autocapitalize = 'off';
sink.autocomplete = 'off';
sink.spellcheck = false;
sink.style.cssText = 'position:fixed;left:0;top:34px;width:1px;height:1px;opacity:0;border:0;padding:0;resize:none;z-index:-1';
document.body.appendChild(sink);

function overlayOpen() {
  return document.querySelector('.overlay.open') !== null;
}

function focusSink() {
  if (!overlayOpen()) {
    sink.focus({ preventScroll: true });
  }
}

const keyboard = new Guacamole.Keyboard(sink);
keyboard.onkeydown = (keysym) => client && client.sendKeyEvent(1, keysym);
keyboard.onkeyup = (keysym) => client && client.sendKeyEvent(0, keysym);
window.addEventListener('blur', () => keyboard.reset());
window.addEventListener('focus', focusSink);
document.addEventListener('click', () => setTimeout(focusSink, 0));
container.addEventListener('mousedown', () => setTimeout(focusSink, 0));

function viewportSize() {
  return { width: Math.floor(container.clientWidth), height: Math.floor(container.clientHeight) };
}

function fail(text) {
  failed = true;
  clearTimeout(reconnectTimer);
  setStatus(text, 'error');
  reloadButton.hidden = false;
}

function scheduleReconnect(reason) {
  if (failed || reconnectTimer) {
    return;
  }
  if (!everConnected || reconnects >= MAX_RECONNECTS || joinToken) {
    fail(reason);
    return;
  }
  reconnects += 1;
  const delay = Math.min(1000 * 2 ** (reconnects - 1), 15000);
  setStatus('Connection lost, retry ' + reconnects + '/' + MAX_RECONNECTS + ' ...', 'error');
  reconnectTimer = setTimeout(() => {
    reconnectTimer = 0;
    start();
  }, delay);
}

function teardown() {
  if (mouse) {
    mouse = null;
  }
  filesystem = null;
  document.getElementById('files').hidden = true;
  if (client) {
    const old = client;
    client = null;
    old.onstatechange = null;
    old.onerror = null;
    try {
      old.disconnect();
    } catch (error) { /* already closed */ }
  }
  container.replaceChildren();
}

function start() {
  teardown();
  failed = false;
  reloadButton.hidden = true;
  setStatus('Connecting ...');

  const tunnelUrl = (location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/guac/tunnel';
  tunnel = new Guacamole.WebSocketTunnel(tunnelUrl);
  const current = new Guacamole.Client(tunnel);
  client = current;

  const display = current.getDisplay();
  const element = display.getElement();
  container.appendChild(element);

  const touch = 'ontouchstart' in window && !window.matchMedia('(pointer: fine)').matches;
  mouse = touch ? new Guacamole.Mouse.Touchscreen(element) : new Guacamole.Mouse(element);
  mouse.onEach(['mousedown', 'mouseup', 'mousemove'], (event) => current.sendMouseState(event.state, true));
  if (!touch) {
    display.oncursor = (canvas, x, y) => display.showCursor(!mouse.setCursor(canvas, x, y));
  }

  current.onclipboard = receiveClipboard;
  current.onfilesystem = (object) => {
    filesystem = object;
    document.getElementById('files').hidden = false;
  };
  current.onrequired = askRequired;

  current.onstatechange = (state) => {
    if (current !== client || failed) {
      return;
    }
    if (state === states.CONNECTED) {
      everConnected = true;
      reconnects = 0;
      setStatus('Verbunden', 'ok');
    } else if (state === states.DISCONNECTED) {
      scheduleReconnect('Getrennt');
    } else if (state === states.CONNECTING || state === states.WAITING) {
      setStatus('Connecting ...');
    }
  };
  current.onerror = (status) => {
    if (current === client) {
      fail(status.message || ('Error ' + status.code));
    }
  };
  tunnel.onerror = (status) => {
    if (current === client) {
      scheduleReconnect(status.message || 'Tunnel error');
    }
  };

  const size = viewportSize();
  const connectParams = new URLSearchParams({ width: size.width, height: size.height, dpi: 96 });
  for (const name of ['vm', 'profile', 'join']) {
    if (pageParams.has(name)) {
      connectParams.set(name, pageParams.get(name));
    }
  }
  current.connect(connectParams.toString());
}

function receiveClipboard(stream, mimetype) {
  if (mimetype === 'text/plain') {
    const reader = new Guacamole.StringReader(stream);
    let data = '';
    reader.ontext = (text) => { data += text; };
    reader.onend = () => {
      if (navigator.clipboard) {
        navigator.clipboard.writeText(data).catch(() => {});
      }
    };
  } else if (mimetype.startsWith('image/')) {
    const reader = new Guacamole.BlobReader(stream, mimetype);
    reader.onend = () => {
      if (navigator.clipboard && window.ClipboardItem) {
        navigator.clipboard.write([new ClipboardItem({ [mimetype]: reader.getBlob() })]).catch(() => {});
      }
    };
  }
}

function askRequired(parameters) {
  const overlay = document.getElementById('required-overlay');
  const form = document.getElementById('required-form');
  const fields = document.getElementById('required-fields');
  const labels = { username: 'Username', password: 'Password', domain: 'Domain' };
  fields.replaceChildren();
  const inputs = parameters.map((name) => {
    const input = document.createElement('input');
    input.name = name;
    input.placeholder = labels[name] || name;
    input.type = name === 'password' ? 'password' : 'text';
    input.autocomplete = name === 'password' ? 'current-password' : 'username';
    fields.appendChild(input);
    return input;
  });
  overlay.classList.add('open');
  if (inputs.length > 0) {
    inputs[0].focus();
  }

  const target = client;
  form.onsubmit = (event) => {
    event.preventDefault();
    for (const input of inputs) {
      const stream = target.createArgumentValueStream('text/plain', input.name);
      const writer = new Guacamole.StringWriter(stream);
      writer.sendText(input.value);
      writer.sendEnd();
    }
    overlay.classList.remove('open');
  };
}

let resizeTimer = 0;
window.addEventListener('resize', () => {
  clearTimeout(resizeTimer);
  resizeTimer = setTimeout(() => {
    if (client) {
      const size = viewportSize();
      client.sendSize(size.width, size.height);
    }
  }, 250);
});

window.addEventListener('beforeunload', () => {
  failed = true;
  if (client) {
    client.disconnect();
  }
});

reloadButton.addEventListener('click', () => {
  reconnects = 0;
  start();
});

document.getElementById('fullscreen').addEventListener('click', () => {
  document.documentElement.requestFullscreen().catch(() => {});
});

function sendKeys(codes) {
  codes.forEach((key) => client.sendKeyEvent(1, key));
  codes.slice().reverse().forEach((key) => client.sendKeyEvent(0, key));
}

document.getElementById('cad').addEventListener('click', () => sendKeys([0xFFE3, 0xFFE9, 0xFFFF]));

document.getElementById('paste').addEventListener('click', async () => {
  try {
    if (navigator.clipboard.read && window.ClipboardItem) {
      const items = await navigator.clipboard.read();
      for (const item of items) {
        const imageType = item.types.find((type) => type.startsWith('image/'));
        if (imageType) {
          const blob = await item.getType(imageType);
          const stream = client.createClipboardStream(imageType);
          const writer = new Guacamole.BlobWriter(stream);
          writer.oncomplete = () => writer.sendEnd();
          writer.sendBlob(blob);
          setStatus('Image sent, now press Ctrl+V in the session', 'ok');
          return;
        }
      }
    }
    const text = await navigator.clipboard.readText();
    const stream = client.createClipboardStream('text/plain');
    const writer = new Guacamole.StringWriter(stream);
    writer.sendText(text);
    writer.sendEnd();
    setStatus('Clipboard sent, now press Ctrl+V in the session', 'ok');
  } catch (error) {
    setStatus('Clipboard not readable', 'error');
  }
});

async function share(readOnly) {
  try {
    const response = await fetch('/api/guac/share', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ tunnel: tunnel.uuid, readOnly }),
    });
    if (!response.ok) {
      setStatus('Sharing not allowed (' + response.status + ')', 'error');
      return;
    }
    const data = await response.json();
    try {
      await navigator.clipboard.writeText(data.url);
      setStatus('Link copied, valid for ' + data.expiresInMinutes + ' min', 'ok');
    } catch (error) {
      window.prompt('Share link', data.url);
    }
  } catch (error) {
    setStatus('Sharing failed', 'error');
  }
}

document.getElementById('share-view')?.addEventListener('click', () => share(true));
document.getElementById('share-control')?.addEventListener('click', () => share(false));

const keysBar = document.getElementById('keys');
document.getElementById('keys-toggle').addEventListener('click', (event) => {
  keysBar.classList.toggle('open');
  event.currentTarget.classList.toggle('on');
});

const sticky = new Set();
const KEY_BUTTONS = [
  ['Esc', 0xFF1B], ['Tab', 0xFF09], ['Ctrl', 0xFFE3, true], ['Alt', 0xFFE9, true],
  ['Umschalt', 0xFFE1, true], ['Win', 0xFFEB, true], ['Pos1', 0xFF50], ['Ende', 0xFF57],
  ['Bild↑', 0xFF55], ['Bild↓', 0xFF56], ['Entf', 0xFFFF], ['←', 0xFF51], ['↑', 0xFF52],
  ['↓', 0xFF54], ['→', 0xFF53],
];

function releaseSticky() {
  for (const button of keysBar.querySelectorAll('button.on')) {
    client.sendKeyEvent(0, Number(button.dataset.key));
    button.classList.remove('on');
    sticky.delete(Number(button.dataset.key));
  }
}

for (const [label, code, isSticky] of KEY_BUTTONS) {
  const button = document.createElement('button');
  button.type = 'button';
  button.textContent = label;
  button.dataset.key = String(code);
  button.addEventListener('click', () => {
    if (!client) {
      return;
    }
    if (isSticky) {
      const active = button.classList.toggle('on');
      client.sendKeyEvent(active ? 1 : 0, code);
      return;
    }
    client.sendKeyEvent(1, code);
    client.sendKeyEvent(0, code);
    releaseSticky();
  });
  keysBar.appendChild(button);
}

const fkeys = document.createElement('select');
fkeys.append(new Option('F-keys', ''));
for (let number = 1; number <= 12; number += 1) {
  fkeys.append(new Option('F' + number, String(0xFFBD + number)));
}
fkeys.addEventListener('change', () => {
  if (fkeys.value && client) {
    const code = Number(fkeys.value);
    client.sendKeyEvent(1, code);
    client.sendKeyEvent(0, code);
    releaseSticky();
  }
  fkeys.value = '';
});
keysBar.appendChild(fkeys);

const filesOverlay = document.getElementById('files-overlay');
const filesList = document.getElementById('files-list');
const filesPath = document.getElementById('files-path');
const filesStatus = document.getElementById('files-status');
const filesInput = document.getElementById('files-input');
let currentPath = '/';

function childPath(name) {
  return (currentPath === '/' ? '' : currentPath) + '/' + name;
}

function parentPath(path) {
  const index = path.lastIndexOf('/');
  return index <= 0 ? '/' : path.slice(0, index);
}

function listDirectory(path) {
  if (!filesystem) {
    return;
  }
  currentPath = path;
  filesPath.textContent = path;
  filesList.replaceChildren();
  filesystem.requestInputStream(path, (stream, mimetype) => {
    if (mimetype !== Guacamole.Object.STREAM_INDEX_MIMETYPE) {
      return;
    }
    const reader = new Guacamole.JSONReader(stream);
    reader.onend = () => renderListing(reader.getJSON());
  });
}

function renderListing(index) {
  filesList.replaceChildren();
  const names = Object.keys(index).sort((left, right) => {
    const leftDir = index[left] === Guacamole.Object.STREAM_INDEX_MIMETYPE;
    const rightDir = index[right] === Guacamole.Object.STREAM_INDEX_MIMETYPE;
    return leftDir === rightDir ? left.localeCompare(right) : (leftDir ? -1 : 1);
  });
  for (const name of names) {
    const isDirectory = index[name] === Guacamole.Object.STREAM_INDEX_MIMETYPE;
    const item = document.createElement('li');
    item.textContent = (isDirectory ? '📁 ' : '📄 ') + name;
    item.addEventListener('click', () => {
      if (isDirectory) {
        listDirectory(childPath(name));
      } else {
        download(name, index[name]);
      }
    });
    filesList.appendChild(item);
  }
  if (names.length === 0) {
    const empty = document.createElement('li');
    empty.textContent = '(leer)';
    filesList.appendChild(empty);
  }
}

function download(name, mimetype) {
  filesStatus.textContent = 'Lade ' + name + ' ...';
  filesystem.requestInputStream(childPath(name), (stream, streamMimetype) => {
    const reader = new Guacamole.BlobReader(stream, streamMimetype || mimetype);
    reader.onprogress = (length) => { filesStatus.textContent = name + ': ' + Math.round(length / 1024) + ' KB'; };
    reader.onend = () => {
      const url = URL.createObjectURL(reader.getBlob());
      const link = document.createElement('a');
      link.href = url;
      link.download = name;
      document.body.appendChild(link);
      link.click();
      link.remove();
      setTimeout(() => URL.revokeObjectURL(url), 10000);
      filesStatus.textContent = name + ' geladen';
    };
  });
}

function upload(file) {
  if (!filesystem) {
    return;
  }
  const stream = filesystem.createOutputStream(file.type || 'application/octet-stream', childPath(file.name));
  const writer = new Guacamole.BlobWriter(stream);
  filesStatus.textContent = 'Sende ' + file.name + ' ...';
  writer.onprogress = (blob, offset) => {
    filesStatus.textContent = file.name + ': ' + Math.round(offset * 100 / Math.max(1, blob.size)) + ' %';
  };
  writer.onerror = (blob, offset, status) => {
    filesStatus.textContent = file.name + ' failed: ' + (status.message || status.code);
  };
  writer.oncomplete = () => {
    writer.sendEnd();
    filesStatus.textContent = file.name + ' hochgeladen';
    setTimeout(() => listDirectory(currentPath), 500);
  };
  writer.sendBlob(file);
}

document.getElementById('files').addEventListener('click', () => {
  filesOverlay.classList.add('open');
  listDirectory('/');
});
document.getElementById('files-close').addEventListener('click', () => filesOverlay.classList.remove('open'));
document.getElementById('files-up').addEventListener('click', () => listDirectory(parentPath(currentPath)));
document.getElementById('files-upload').addEventListener('click', () => filesInput.click());
filesInput.addEventListener('change', () => {
  for (const file of filesInput.files) {
    upload(file);
  }
  filesInput.value = '';
});

container.addEventListener('dragover', (event) => {
  if (filesystem && event.dataTransfer && event.dataTransfer.types.includes('Files')) {
    event.preventDefault();
    container.classList.add('drop');
  }
});
container.addEventListener('dragleave', () => container.classList.remove('drop'));
container.addEventListener('drop', (event) => {
  container.classList.remove('drop');
  if (!filesystem || !event.dataTransfer || event.dataTransfer.files.length === 0) {
    return;
  }
  event.preventDefault();
  currentPath = '/';
  for (const file of event.dataTransfer.files) {
    upload(file);
  }
  filesOverlay.classList.add('open');
  listDirectory('/');
});

focusSink();
start();
