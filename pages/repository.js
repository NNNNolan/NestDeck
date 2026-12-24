const project = new URL(repository).pathname;
const api = 'https://api.github.com/repos' + project;
const raw = 'https://raw.githubusercontent.com' + project + '/master/';

async function getResource(url) {
  const response = await fetch(url, { credentials: 'omit', signal: AbortSignal.timeout(10000) });
  if (!response.ok) throw new Error(url + ' returned HTTP ' + response.status);
  return response;
}

// The source tree can be ahead of the latest published binary release.
async function showSourceVersion() {
  const response = await getResource(raw + 'Directory.Build.props');
  const xml = new DOMParser().parseFromString(await response.text(), 'application/xml');
  const version = xml.querySelector('Project > PropertyGroup > Version')?.textContent.trim();
  if (!/^\d+\.\d+\.\d+(?:-[\w.-]+)?$/.test(version)) throw new Error('Invalid project version');
  select('#source-version').textContent = 'v' + version;
}

function downloadLink(asset, label) {
  const link = document.createElement('a');
  link.href = asset.browser_download_url;
  link.title = asset.name;
  link.textContent = label;
  return link;
}

function packageMenu(os, links, zh, en) {
  if (!links.length) return;
  const details = document.createElement('details');
  const summary = document.createElement('summary');
  setCopy(summary, zh, en);
  const list = document.createElement('div');
  list.append(...links);
  details.append(summary, list);
  details.name = 'package-picker';
  select('#' + os + ' .packages').append(details);
}

function showPackages(release) {
  if (release.draft || release.prerelease || !/^v\d+\.\d+\.\d+$/.test(release.tag_name)) return false;
  const version = release.tag_name.slice(1);
  const assets = new Map();
  for (const asset of release.assets) {
    const expected = repository + '/releases/download/' + release.tag_name + '/' + asset.name;
    if (asset.browser_download_url === expected && asset.state === 'uploaded' && asset.size > 0) {
      assets.set(asset.name, asset);
    }
  }
  const prefix = 'NestDeck-' + version + '-';
  function choices(options) {
    return options.flatMap(([name, label]) => {
      const asset = assets.get(name);
      return asset ? [downloadLink(asset, label)] : [];
    });
  }
  const windows = [[prefix + 'online-setup.exe', 'Online EXE']];
  const windowsPortable = [];
  const linux = [];
  const linuxPortable = [];
  const mac = [];
  const macPortable = [];
  for (const arch of ['x64', 'arm64']) {
    const cpu = arch === 'x64' ? 'x64' : 'ARM64';
    const macCpu = arch === 'x64' ? 'Intel' : 'Apple Silicon';
    const rpm = arch === 'x64' ? 'x86_64' : 'aarch64';
    const deb = arch === 'x64' ? 'amd64' : 'arm64';
    windows.push([prefix + 'win-' + arch + '-setup.exe', cpu + ' EXE']);
    windowsPortable.push([prefix + 'win-' + arch + '.zip', cpu + ' ZIP']);
    mac.push([prefix + 'osx-' + arch + '.dmg', macCpu + ' DMG']);
    macPortable.push([prefix + 'osx-' + arch + '.tar.gz', macCpu + ' tar.gz']);
    linux.push(['nestdeck_' + version + '_' + deb + '.deb', cpu + ' DEB'],
      ['nestdeck-' + version + '-1.' + rpm + '.rpm', cpu + ' RPM']);
    linuxPortable.push([prefix + rpm + '.AppImage', cpu + ' AppImage'],
      [prefix + 'linux-' + arch + '.tar.gz', cpu + ' tar.gz']);
  }
  for (const [os, installers, portable] of [
    ['windows', windows, windowsPortable], ['macos', mac, macPortable], ['linux', linux, linuxPortable]
  ]) {
    packageMenu(os, choices(installers), '安装包', 'Installer');
    packageMenu(os, choices(portable), '便携版', 'Portable');
  }
  select('#android .packages').append(...choices([[prefix + 'android.apk', 'APK ↓']]));
  select('#ios .packages').append(...choices([[prefix + 'ios-arm64-unsigned.ipa', 'IPA ↓']]));
  if (!select('.packages a')) return false;
  select('#version').textContent = release.tag_name;
  select('#release-link').href = repository + '/releases/tag/' + release.tag_name;
  return true;
}

document.addEventListener('click', event => {
  const opened = select('.packages details[open]');
  if (opened && !opened.querySelector('summary').contains(event.target)) opened.open = false;
});
document.addEventListener('keydown', event => {
  const opened = select('.packages details[open]');
  if (event.key === 'Escape' && opened) {
    opened.open = false;
    opened.querySelector('summary').focus();
  }
});

async function loadDownloads() {
  const status = select('.availability');
  try {
    const response = await getResource(api + '/releases/latest');
    if (showPackages(await response.json())) {
      status.hidden = true;
    } else {
      setCopy(status, '最新正式版中暂无 NestDeck 安装包，可先下载源码构建。',
        'The latest release has no NestDeck packages yet. You can build from source.');
    }
  } catch (error) {
    console.warn('Release lookup failed', error);
    setCopy(status, '暂时无法读取安装包列表，请前往 GitHub Releases 查看。',
      'The package list is unavailable. Check GitHub Releases for downloads.');
  }
}

const downloads = new IntersectionObserver(([entry]) => {
  if (!entry.isIntersecting) return;
  downloads.disconnect();
  showSourceVersion().catch(error => console.warn('Source version lookup failed', error));
  loadDownloads();
}, { rootMargin: '400px' });
downloads.observe(select('#download'));

const changelog = select('#changelog');
const versions = select('#versions');
const notesText = select('#notes-text');
const notesLanguage = select('#notes-language');
const retry = select('#retry');
const cache = new Map();
let requestNumber = 0;
let versionLookup;

// The repository uses release-notes-MAJOR.MINOR.PATCH[-prerelease].md.
function compareVersions(a, b) {
  for (let i = 1; i <= 3; i++) {
    if (a[i] !== b[i]) return Number(b[i]) - Number(a[i]);
  }
  if (!a[4] || !b[4]) return Number(!!a[4]) - Number(!!b[4]);
  return b[4].localeCompare(a[4], 'en', { numeric: true });
}

async function getVersions() {
  const response = await getResource(api + '/contents/changelogs?ref=master');
  const files = await response.json();
  const pattern = /^release-notes-(\d+)\.(\d+)\.(\d+)(?:-([\w.-]+))?\.md$/;
  const matches = files.filter(file => file.type === 'file')
    .map(file => pattern.exec(file.name)).filter(Boolean).sort(compareVersions);
  if (!matches.length) throw new Error('No release notes found');
  for (const match of matches) {
    const tag = 'v' + match[0].slice('release-notes-'.length, -3);
    versions.add(new Option(tag, match[0]));
  }
  versions.hidden = false;
  notesLanguage.disabled = false;
}

// Only render the formatting used by the release files. Raw HTML stays text.
function addFormatting(target, line) {
  for (const part of line.split(/(`[^`]+`|\*\*.+?\*\*)/)) {
    if (part.startsWith('`') && part.endsWith('`') && part.length > 2) {
      const code = document.createElement('code');
      code.textContent = part.slice(1, -1);
      target.append(code);
    } else if (part.startsWith('**') && part.endsWith('**') && part.length > 4) {
      const bold = document.createElement('strong');
      bold.textContent = part.slice(2, -2);
      target.append(bold);
    } else {
      target.append(part);
    }
  }
}

function renderNotes(markdown) {
  const content = document.createDocumentFragment();
  const sections = markdown.replace(/\r/g, '').split(/^## (English|简体中文)\s*$/m);
  const languageIndex = sections.indexOf(changelog.lang === 'en' ? 'English' : '简体中文');
  const body = languageIndex < 0 ? sections.at(-1) : sections[languageIndex + 1];
  let list;
  for (const line of body.split('\n')) {
    if (!line.trim()) continue;
    if (line.startsWith('- ')) {
      if (!list) {
        list = document.createElement('ul');
        content.append(list);
      }
      const item = document.createElement('li');
      addFormatting(item, line.slice(2));
      list.append(item);
    } else {
      list = null;
      const heading = /^#{1,6} /.test(line);
      const block = document.createElement(heading ? 'h3' : 'p');
      addFormatting(block, line.replace(/^#{1,6} /, ''));
      content.append(block);
    }
  }
  notesText.replaceChildren(content);
  notesText.parentElement.scrollTop = 0;
}

async function updateNotes() {
  const current = ++requestNumber;
  const english = changelog.lang === 'en';
  translateLabels(changelog, english);
  retry.hidden = true;
  notesLanguage.textContent = english ? '简体中文' : 'English';
  notesLanguage.lang = english ? 'zh-CN' : 'en';
  notesText.textContent = english ? 'Loading release notes…' : '正在加载更新日志…';
  notesLanguage.disabled = versions.hidden;
  try {
    if (!versions.length) {
      versionLookup ??= getVersions().finally(() => { versionLookup = null; });
      await versionLookup;
      if (current !== requestNumber) return;
    }
    const file = versions.value;
    if (!cache.has(file)) {
      const response = await getResource(raw + 'changelogs/' + file);
      const markdown = await response.text();
      if (!markdown.trim()) throw new Error('Empty release notes');
      cache.set(file, markdown);
    }
    if (current === requestNumber) renderNotes(cache.get(file));
  } catch (error) {
    if (current !== requestNumber) return;
    console.warn('Release notes lookup failed', error);
    notesText.textContent = english ? 'Could not load release notes from GitHub.' : '暂时无法从 GitHub 读取更新日志。';
    retry.hidden = false;
  }
}

select('#changes').addEventListener('click', () => {
  changelog.lang = language.value;
  if (versions.length) versions.selectedIndex = 0;
  changelog.showModal();
  updateNotes();
});
select('#notes-close').addEventListener('click', () => changelog.close());
notesLanguage.addEventListener('click', () => {
  changelog.lang = changelog.lang === 'en' ? 'zh-CN' : 'en';
  updateNotes();
});
versions.addEventListener('change', updateNotes);
retry.addEventListener('click', updateNotes);
