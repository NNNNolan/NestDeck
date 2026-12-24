const select = selector => document.querySelector(selector);
const repository = select('#repository').href;
const language = select('#language');
const navigation = select('#navigation');
const menu = select('.menu');
const viewer = select('#viewer');
const views = [...document.querySelectorAll('#views button')];
const theme = select('#theme');
let active = 0;
let light = false;

function showMenu(open) {
  menu.setAttribute('aria-expanded', open);
  navigation.classList.toggle('open', open);
}
menu.addEventListener('click', () => showMenu(!navigation.classList.contains('open')));
document.addEventListener('click', event => {
  if (!menu.contains(event.target)) showMenu(false);
});
document.addEventListener('keydown', event => {
  if (event.key === 'Escape' && navigation.classList.contains('open')) {
    showMenu(false);
    menu.focus();
  }
});

function renderView(index) {
  active = (index + views.length) % views.length;
  const button = views[active];
  const title = button.querySelector('span').textContent;
  const src = './assets/' + button.dataset.view + (light ? '-light.png' : '-dark.png');
  views.forEach(item => item.setAttribute('aria-pressed', item === button));
  select('#screen').classList.toggle('light', light);
  theme.setAttribute('aria-pressed', light);
  select('#shot').src = src;
  select('#shot').alt = 'NestDeck ' + title;
  select('#view-name').textContent = title;
  select('#large-shot').src = src;
  select('#large-shot').alt = 'NestDeck ' + title;
}
views.forEach((button, index) => button.addEventListener('click', () => renderView(index)));
theme.addEventListener('click', () => {
  light = !light;
  renderView(active);
});
select('#screen').addEventListener('click', () => viewer.showModal());
select('#expand').addEventListener('click', () => viewer.showModal());
select('#previous').addEventListener('click', () => renderView(active - 1));
select('#next').addEventListener('click', () => renderView(active + 1));
select('#close').addEventListener('click', () => viewer.close());
viewer.addEventListener('click', event => {
  if (event.target === viewer) viewer.close();
});
viewer.addEventListener('keydown', event => {
  if (event.key === 'ArrowLeft') renderView(active - 1);
  if (event.key === 'ArrowRight') renderView(active + 1);
});

for (const label of document.querySelectorAll('[data-en], [data-label]')) {
  label.dataset.zh = label.dataset.label ? label.getAttribute('aria-label') : label.textContent;
}
function setCopy(label, zh, en) {
  label.dataset.zh = zh;
  label.dataset.en = en;
  label.textContent = language.value === 'en' ? en : zh;
}
function translateLabels(root, english) {
  for (const label of root.querySelectorAll('[data-zh]')) {
    if (label.dataset.label) label.setAttribute('aria-label', english ? label.dataset.label : label.dataset.zh);
    else label.textContent = english ? label.dataset.en : label.dataset.zh;
  }
}
function translate() {
  const english = language.value === 'en';
  document.documentElement.lang = language.value;
  document.title = english ? 'NestDeck — Cross-platform terminals and remote desktops' : 'NestDeck — 跨平台终端与远程桌面';
  translateLabels(document, english);
  select('#guide').href = repository + '/blob/master/' + (english ? 'README.md' : 'README.zh-CN.md');
  renderView(active);
}
language.value = new URLSearchParams(location.search).get('lang') === 'en' ? 'en' : 'zh-CN';
language.addEventListener('change', () => {
  translate();
  const url = new URL(location.href);
  url.searchParams.set('lang', language.value);
  if (location.protocol !== 'file:') history.replaceState(null, '', url);
});
translate();
