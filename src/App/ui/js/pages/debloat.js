// Debloat levels: Recommended, Strong, Full. Each level shows exactly which tweaks and apps it will change before it is applied,
// makes a restore point first when Windows can, and records everything as ONE undo entry.
import { html, useState, useRpc, useJob, act, t, num, confirmDialog, askElevation, go } from '../lib/core.js';
import { restartNotice, ExplorerRestartBanner } from './tweaks.js';
import { Page, Card, Btn, Chip, Check, Banner, Async, Modal, JobBar, AdminChip, Loading, SimulationNote } from '../lib/ui.js';

const TONE = { recommended: 'good', strong: 'info', full: 'warn' };
const RISK = { safe: null, moderate: ['Dikkat', 'Moderate', 'warn'], advanced: ['İleri düzey', 'Advanced', 'bad'] };
const LEVEL_NAME = { recommended: ['Önerilen', 'Recommended'], strong: ['Güçlü', 'Strong'], full: ['Tam', 'Full'] };

function restorePointText(state) {
  return {
    ok: t('Başlamadan önce Windows geri yükleme noktası oluşturulur.', 'A Windows restore point is created before anything changes.'),
    'protection-off': t('Sistem Koruması kapalı olduğu için geri yükleme noktası oluşturulamaz (Ayarlar > Sistem > Sistem Koruması\'ndan açabilirsiniz). Değişiklikler yine de Geri Alma Merkezi\'nden geri alınabilir.', 'System Protection is off, so no restore point can be created (turn it on in System Protection settings). Changes can still be undone from the Undo Center.'),
    'needs-admin': t('Geri yükleme noktası yönetici yetkisi ister; yönetici olarak çalışmıyorsunuz, bu adım atlanır.', 'A restore point needs administrator rights; you are not running as administrator, so this step is skipped.'),
    simulated: t('Simülasyon modu: geri yükleme noktası oluşturulmaz.', 'Simulation mode: no restore point is created.'),
  }[state] || '';
}

function Preview({ levelId, onClose, onApplied }) {
  const [xbox, setXbox] = useState(false);
  const [newUsers, setNewUsers] = useState(false);
  const [rp, setRp] = useState(true);
  const [result, setResult] = useState(null);
  const p = useRpc('debloat.preview', { level: levelId, includeXbox: xbox }, { deps: [levelId, xbox] });
  const job = useJob();
  const d = p.data;
  const todo = d ? d.tweaks.filter((x) => x.status === 'todo') : [];
  const noEffect = d ? d.tweaks.filter((x) => x.status === 'noEffect') : [];
  const done = d ? d.tweaks.filter((x) => x.status === 'done') : [];
  const needAdmin = todo.filter((x) => x.admin).length;
  const rpOk = d && d.restorePoint === 'ok';

  const apply = async () => {
    const lvl = d.level;
    const ok = await confirmDialog({
      title: t(`"${lvl.title}" düzeyi uygulansın mı?`, `Apply the "${lvl.title}" level?`),
      body: t(`${todo.length} ayar değiştirilecek, ${d.apps.length} uygulama kaldırılacak. Ayarlar tek bir kayıt olarak Geri Alma Merkezi'ne yazılır ve tek tıkla geri alınır. Kaldırılan uygulamalar Geri Alma ile geri gelmez; Microsoft Mağazası'ndan yeniden kurulabilir.`,
        `${todo.length} tweaks will be changed and ${d.apps.length} apps removed. The tweaks are recorded as one Undo Center entry and are undone with one click. Removed apps do not come back through Undo; reinstall them from the Microsoft Store.`)
        + (lvl.warning ? '\n\n' + lvl.warning : ''),
      confirm: t('Uygula', 'Apply'), danger: lvl.id === 'full',
    });
    if (!ok) return;
    const r = await act(() => job.run('debloat.apply', { level: levelId, includeXbox: xbox, newUsers, restorePoint: rp }));
    if (r) { setResult(r); onApplied(); if (!r.simulated && r.restart === 'explorer') restartNotice('explorer'); }
  };

  const adminBanner = d && needAdmin > 0 && !d.elevated && !d.simulated && html`<${Banner} tone="warn" icon="shield"
    action=${html`<${Btn} size="sm" onClick=${askElevation}>${t('Yönetici olarak yeniden başlat', 'Restart as administrator')}<//>`}>
    ${t(`${needAdmin} ayar yönetici yetkisi ister ve şimdilik atlanacak.`, `${needAdmin} tweaks need administrator rights and will be skipped for now.`)}<//>`;

  return html`<${Modal} wide title=${t('Debloat', 'Debloat') + (d ? ': ' + d.level.title : '')} onClose=${onClose}
    footer=${html`<${Btn} kind="ghost" onClick=${onClose}>${result ? t('Kapat', 'Close') : t('Vazgeç', 'Cancel')}<//>
      ${!result && html`<${Btn} kind=${levelId === 'full' ? 'danger' : 'primary'} icon="sparkles" disabled=${!d || job.running || (todo.length + d.apps.length === 0)} busy=${job.running} onClick=${apply}>
        ${t('Uygula', 'Apply')}${d ? ` (${todo.length + d.apps.length})` : ''}<//>`}`}>
    ${p.error && !d ? html`<${Banner} tone="bad">${p.error.message}<//>` : d === undefined ? html`<${Loading} lines=${8} />` : result ? html`<div class="col gap-l">
      ${result.nothing ? html`<${Banner} tone="good" icon="check">${t('Bu düzeydeki her şey zaten uygulanmış.', 'Everything in this level is already applied.')}<//>` : html`
        <${Banner} tone=${result.simulated ? 'info' : 'good'} icon=${result.simulated ? 'flask' : 'check'}>
          ${result.simulated ? t('Simülasyon: hiçbir şey değiştirilmedi; yalnızca kayıt oluşturuldu.', 'Simulation: nothing was changed; only a record was made.')
            : t(`${result.tweaksApplied} ayar uygulandı, ${result.apps.filter((a) => a.status === 'removed').length} uygulama kaldırıldı.`, `${result.tweaksApplied} tweaks applied, ${result.apps.filter((a) => a.status === 'removed').length} apps removed.`)}<//>
        ${result.failed > 0 && html`<${Banner} tone="warn" icon="alert">${t(`${result.failed} değişiklik uygulanamadı; ayrıntılar Geri Alma Merkezi'nde.`, `${result.failed} changes could not be applied; see the Undo Center for details.`)}<//>`}
        ${result.skippedForElevation.length > 0 && html`<${Banner} tone="warn" icon="shield">${t(`${result.skippedForElevation.length} ayar yönetici yetkisi gerektirdiği için atlandı.`, `${result.skippedForElevation.length} tweaks were skipped because they need administrator rights.`)}<//>`}
        <div class="small muted">${{ created: t('Geri yükleme noktası oluşturuldu.', 'A restore point was created.'), 'skipped-recent': t('Windows son 24 saatte zaten bir geri yükleme noktası oluşturduğu için yenisini yapmadı.', 'Windows did not make another restore point because it made one in the last 24 hours.'),
          declined: t('Geri yükleme noktası istenmedi.', 'No restore point was requested.') }[result.restorePoint] || restorePointText(result.restorePoint)}</div>
        ${result.restart && result.restart !== 'none' && html`<${Chip} icon="refresh">${{ explorer: t('Gezgin yeniden başlatılmalı', 'Explorer needs a restart'), logoff: t('Oturumu kapatıp açın', 'Sign out and in'), reboot: t('Yeniden başlatma gerekir', 'Needs a reboot') }[result.restart]}<//>`}
        <div class="row gap-s"><${Btn} icon="history" onClick=${() => { onClose(); go('backup'); }}>${t('Geri Alma Merkezi\'ni aç', 'Open the Undo Center')}<//></div>`}
    </div>` : html`<div class="col gap-l">
      ${d.simulated && html`<${Banner} tone="info" icon="flask">${t('Simülasyon modu: hiçbir şey değiştirilmez.', 'Simulation mode: nothing is changed.')}<//>`}
      <div class="small muted">${d.level.description}</div>
      ${d.level.warning && html`<${Banner} tone="warn" icon="alert">${d.level.warning}<//>`}
      ${adminBanner}
      <div>
        <div class="b" style=${{ marginBottom: '6px' }}>${t(`Ayarlar (${todo.length} değişecek)`, `Tweaks (${todo.length} will change)`)}</div>
        <div class="col" style=${{ gap: 0, maxHeight: '260px', overflow: 'auto' }}>
          ${todo.length === 0 && html`<div class="small dim">${t('Değişecek ayar yok.', 'No tweaks to change.')}</div>`}
          ${todo.map((x) => html`<div key=${x.id} class="item" style=${{ padding: '6px 0' }}>
            <div class="grow"><div class="row wrap gap-s"><span class="t">${x.title}</span>
              ${x.admin && html`<${AdminChip} />`}${RISK[x.risk] && html`<${Chip} tone=${RISK[x.risk][2]}>${t(RISK[x.risk][0], RISK[x.risk][1])}<//>`}
              <${Chip}>${t(...LEVEL_NAME[x.added])}<//></div>
              ${x.warning && html`<div class="tiny warn">${x.warning}</div>`}${x.runtimeWarning && html`<div class="tiny warn">${x.runtimeWarning}</div>`}</div>
          </div>`)}
          ${noEffect.map((x) => html`<div key=${x.id} class="item dim" style=${{ padding: '6px 0' }}><div class="grow"><span class="t">${x.title}</span>
            <div class="tiny">${t(`Windows sürümünüzde (${d.editionName || '?'}) etkisi yok: atlanacak.`, `No effect on your Windows edition (${d.editionName || '?'}): will be skipped.`)}</div></div></div>`)}
          ${done.length > 0 && html`<div class="tiny dim" style=${{ paddingTop: '6px' }}>${t(`${done.length} ayar zaten uygulanmış.`, `${done.length} tweaks are already applied.`)}</div>`}
        </div>
      </div>
      <div>
        <div class="b" style=${{ marginBottom: '6px' }}>${t(`Uygulamalar (${d.apps.length} kurulu)`, `Apps (${d.apps.length} installed)`)}</div>
        <div class="col" style=${{ gap: 0, maxHeight: '200px', overflow: 'auto' }}>
          ${d.apps.length === 0 && html`<div class="small dim">${t('Bu düzeyin kaldıracağı kurulu uygulama bulunamadı.', 'None of the apps this level removes are installed.')}</div>`}
          ${d.apps.map((a) => html`<div key=${a.id} class="item" style=${{ padding: '6px 0' }}><div class="grow"><span class="t">${a.name}</span>
            <div class="tiny dim">${a.reason}</div>${a.warning && html`<div class="tiny warn">${a.warning}</div>`}</div></div>`)}
        </div>
        <div class="tiny dim mt-s">${t('Mağaza, Uygulama Yükleyici, Fotoğraflar, Hesap Makinesi, Terminal, güvenlik ve çerçeve paketleri hiçbir düzeyde kaldırılmaz.', 'The Store, App Installer, Photos, Calculator, Terminal, security and framework packages are never removed at any level.')}</div>
      </div>
      ${levelId === 'full' && d.xboxApps.length > 0 && html`<label class="row gap-s"><${Check} checked=${xbox} onChange=${setXbox} />
        <div><div class="b">${t(`Xbox uygulamalarını da kaldır (${d.xboxApps.length} kurulu)`, `Also remove the Xbox apps (${d.xboxApps.length} installed)`)}</div>
        <div class="tiny warn">${t('Game Pass ve Xbox oyunları bu uygulamalara ihtiyaç duyabilir. Oyun hizmetleri kullanıyorsanız işaretlemeyin.', 'Game Pass and Xbox games may need these apps. Leave this off if you use those services.')}</div></div></label>`}
      <div class="col" style=${{ gap: '8px' }}>
        <label class="row gap-s"><${Check} checked=${rp && rpOk} disabled=${!rpOk} onChange=${setRp} /><span class="small">${restorePointText(d.restorePoint)}</span></label>
        ${d.apps.length > 0 && html`<label class="row gap-s"><${Check} checked=${newUsers && d.elevated} disabled=${!d.elevated} onChange=${setNewUsers} />
          <span class="small">${t('Uygulamaları sonradan oluşturulacak kullanıcı hesapları için de kaldır (yönetici yetkisi ister).', 'Also remove the apps for user accounts created later (needs administrator rights).')}${!d.elevated ? ' ' + t('Şu an yönetici değilsiniz.', 'You are not running as administrator.') : ''}</span></label>`}
      </div>
      <${JobBar} job=${job.job} />
    </div>`}
  <//>`;
}

// Its own page in the menu, so it is easy to find; the same card also stays at the top of Windows Tweaks.
export default function DebloatPage() {
  return html`<${Page} title=${t('Debloat', 'Debloat')}
    desc=${t('Windows\'taki reklamları, yapay zekâ özelliklerini, gereksiz uygulamaları ve telemetriyi üç düzeyde temizler. Her şey tek tıkla geri alınabilir.', 'Removes ads, AI features, unneeded apps and telemetry from Windows in three levels. Everything can be undone in one click.')}
    actions=${html`<${Btn} icon="sliders" kind="ghost" onClick=${() => go('tweaks')}>${t('Tek tek ayarlar', 'Individual tweaks')}<//>`}>
    <div class="col" style=${{ gap: '14px' }}><${SimulationNote} /><${ExplorerRestartBanner} /><${DebloatSection} /></div>
  <//>`;
}

export function DebloatSection({ onChanged }) {
  const lv = useRpc('debloat.levels');
  const [open, setOpen] = useState(null);
  return html`<${Card} title=${t('Debloat', 'Debloat')} icon="sparkles"
    sub=${t('Üç düzey, her biri uygulanmadan önce tam olarak neyi değiştireceğini gösterir', 'Three levels; each shows exactly what it will change before it is applied')}>
    <${Async} state=${lv}>${(d) => html`<div class="col gap-l">
      <div class="small muted">${t('Her düzey bir öncekini içerir. Uygulamak tek bir Geri Alma kaydı oluşturur; Sistem Koruması açıksa önce geri yükleme noktası alınır. Hiçbir düzey Defender, güvenlik güncellemeleri ya da Windows Update\'i kapatmaz.',
        'Each level includes the one before it. Applying one creates a single Undo Center entry, with a restore point first when System Protection is on. No level turns off Defender, security updates or Windows Update.')}</div>
      <div class="grid c3">
        ${d.levels.map((l) => html`<div key=${l.id} class="card pad col">
          <div class="row"><b class="grow">${l.title}</b><${Chip} tone=${TONE[l.id]}>${l.toChange === 0 ? t('Tamam', 'Done') : t(`${num(l.toChange)} ayar`, `${num(l.toChange)} tweaks`)}<//></div>
          <div class="small muted grow">${l.description}</div>
          <div class="tiny dim">${t(`${num(l.tweaks)} ayar kapsamda, ${num(l.alreadyDone)} zaten uygulanmış`, `${num(l.tweaks)} tweaks in scope, ${num(l.alreadyDone)} already applied`)}
            ${l.noEffect > 0 ? ' · ' + t(`${l.noEffect} tanesi ${d.editionName || 'bu'} sürümünde etkisiz`, `${l.noEffect} ignored on ${d.editionName || 'this'} edition`) : ''}
            ${l.needAdmin > 0 ? ' · ' + t(`${l.needAdmin} yönetici ister`, `${l.needAdmin} need admin`) : ''}</div>
          <${Btn} size="sm" kind=${l.toChange ? 'primary' : ''} onClick=${() => setOpen(l.id)}>${t('İncele ve uygula', 'Review and apply')}<//>
        </div>`)}
      </div>
    </div>`}<//>
    ${open && html`<${Preview} levelId=${open} onClose=${() => { setOpen(null); lv.reload(); }} onApplied=${() => { lv.reload(); onChanged && onChanged(); }} />`}
  <//>`;
}
