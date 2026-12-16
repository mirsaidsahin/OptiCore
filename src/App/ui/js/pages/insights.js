// Performance Intelligence: findings with evidence, live diagnosis, history and before/after.
import {
  html, useState, useEffect, useRpc, useJob, call, act, t, cx, go, num, pct, bytes, ghz, temp, ms, date, dateTime, clock, duration, ago, toast,
} from '../lib/core.js';
import { Page, Card, Tabs, Btn, Chip, Bar, Banner, Empty, Loading, JobBar, Icon, Stat, KV, Async, Switch, Check, Select } from '../lib/ui.js';
import { Ring, LineChart, BarList } from '../lib/charts.js';

const TABS = ['findings', 'live', 'history', 'compare', 'weekly'];
const SEV_ICON = { critical: 'alert', warning: 'alert', info: 'info', good: 'check' };
const SEV_LABEL = { critical: ['Kritik', 'Critical'], warning: ['Uyarı', 'Warning'], info: ['Bilgi', 'Info'], good: ['İyi', 'Good'] };
const SEV_TONE = { critical: 'bad', warning: 'warn', info: 'info', good: 'good' };

export function FindingCard({ f, onChanged }) {
  const run = (a) => {
    if (a.route) return go(a.route);
    return act(() => call(a.method, a.params || {}), a.label).then((ok) => { if (ok !== undefined && onChanged) onChanged(); });
  };
  return html`<div class=${cx('finding', f.severity)} style=${f.ignored ? { opacity: 0.55 } : null}>
    <div class="finding-ico"><${Icon} name=${SEV_ICON[f.severity]} /></div>
    <div class="grow">
      <div class="row wrap gap-s">
        <h4>${f.title}</h4>
        <${Chip} tone=${SEV_TONE[f.severity]}>${t(...SEV_LABEL[f.severity])}<//>
        ${f.penalty > 0 && !f.ignored && html`<span class="tiny dim">−${f.penalty} ${t('puan', 'pts')}</span>`}
      </div>
      <p class="sel">${f.detail}</p>
      ${f.evidence.length > 0 && html`<div class="evidence">${f.evidence.map((e) => html`<span key=${e.label}>${e.label}: <b>${e.value}</b></span>`)}</div>`}
      ${f.impact && html`<div class="small mt-s"><span class="acc b">${t('Beklenen etki', 'Expected effect')}:</span> <span class="muted">${f.impact}</span></div>`}
      <div class="row wrap gap-s mt">
        ${f.actions.map((a, i) => html`<${Btn} key=${i} size="sm" kind=${i === 0 ? 'primary' : ''} onClick=${() => run(a)}>${a.label}<//>`)}
        ${onChanged && html`<${Btn} size="sm" kind="ghost" icon=${f.ignored ? 'eye' : 'eyeOff'}
          onClick=${() => call('insights.ignore', { id: f.id, ignore: !f.ignored }).then(onChanged)}>${f.ignored ? t('Yoksaymayı kaldır', 'Stop ignoring') : t('Yoksay', 'Ignore')}<//>`}
      </div>
    </div>
  </div>`;
}

function Findings() {
  const report = useRpc('insights.summary');
  const job = useJob();
  const [group, setGroup] = useState('all');
  const [showIgnored, setShowIgnored] = useState(false);
  const [explain, setExplain] = useState(false);

  const analyze = () => act(async () => { await job.run('insights.analyze'); report.reload(); }, t('Analiz tamamlandı', 'Analysis finished'));
  useEffect(() => { if (report.data && report.data.quick && !job.running) analyze(); }, [report.data && report.data.quick]);

  if (report.data === undefined) return html`<${Loading} lines=${8} height=${20} />`;
  const r = report.data;
  const visible = r.findings.filter((f) => (group === 'all' || f.group === group) && (showIgnored || !f.ignored));
  const count = (g) => r.findings.filter((f) => f.group === g && !f.ignored && f.severity !== 'info' && f.severity !== 'good').length;

  return html`<div class="col gap-l">
    <div class="card pad row gap-l wrap">
      <${Ring} value=${r.score} size=${112} stroke=${10} color=${r.grade === 'poor' ? 'var(--bad)' : r.grade === 'fair' ? 'var(--warn)' : null}>
        <b class="num" style=${{ fontSize: '30px', fontFamily: 'var(--display)' }}>${r.score}</b>
      <//>
      <div class="grow col" style=${{ gap: '7px', minWidth: '280px' }}>
        ${r.parts.map((p) => html`<div key=${p.id} class="subscore"><span>${p.label}</span><${Bar} value=${p.score} tone=${p.score >= 85 ? 'good' : p.score >= 60 ? 'warn' : 'bad'} /><b>${p.score}</b></div>`)}
      </div>
      <div class="col" style=${{ alignItems: 'flex-end' }}>
        <div class="row gap-s">
          <${Chip} tone=${r.critical ? 'bad' : null}>${r.critical} ${t('kritik', 'critical')}<//>
          <${Chip} tone=${r.warnings ? 'warn' : null}>${r.warnings} ${t('uyarı', 'warnings')}<//>
        </div>
        <div class="tiny dim">${t('Son ölçüm', 'Measured')}: ${clock(r.time)}</div>
        <div class="row gap-s">
          <${Btn} size="sm" kind="ghost" icon="info" onClick=${() => setExplain(!explain)}>${t('Puan nasıl hesaplanır?', 'How is it scored?')}<//>
          <${Btn} kind="primary" icon="refresh" busy=${job.running} onClick=${analyze}>${t('Tam analiz', 'Full analysis')}<//>
        </div>
      </div>
    </div>
    <${JobBar} job=${job.job} onCancel=${job.cancel} />
    ${explain && html`<${Banner} tone="info" icon="scale">
      <div class="small">${t('Her grup 100 puanla başlar; o gruptaki her uyarı ve kritik bulgu, kartında yazan puanı düşürür. Genel puan grupların ağırlıklı ortalamasıdır',
        'Every group starts at 100; each warning or critical finding in it subtracts the points shown on its card. The overall score is the weighted average of the groups')}
        (${r.parts.map((p) => `${p.label} %${p.weight}`).join(', ')}). ${t('Herhangi bir kritik bulgu varken genel puan 74\'ü geçemez. Yoksaydığınız bulgular puanı etkilemez.',
        'While any critical finding is open the overall score cannot exceed 74. Findings you ignore do not affect the score.')}</div>
    <//>`}
    <div class="row wrap">
      <${Tabs} value=${group} onChange=${setGroup} items=${[{ id: 'all', label: t('Tümü', 'All'), count: r.findings.filter((f) => !f.ignored).length },
        ...r.parts.map((p) => ({ id: p.id, label: p.label, count: count(p.id) || null }))]} />
      <label class="row gap-s small muted sp" style=${{ cursor: 'pointer' }}><${Check} checked=${showIgnored} onChange=${setShowIgnored} />${t('Yoksayılanları göster', 'Show ignored')}</label>
    </div>
    <div class="card">
      ${visible.length === 0
        ? html`<${Empty} icon="check" title=${t('Bu grupta bulgu yok', 'No findings in this group')} text=${t('Ölçülen her şey beklenen aralıkta.', 'Everything measured is within the expected range.')} />`
        : visible.map((f) => html`<${FindingCard} key=${f.id} f=${f} onChanged=${report.reload} />`)}
    </div>
  </div>`;
}

function Live({ autostart }) {
  const job = useJob();
  const [result, setResult] = useState(null);
  const start = () => act(async () => { setResult(null); setResult(await job.run('insights.live')); });
  useEffect(() => { if (autostart) start(); }, []);
  const tones = { thermal: 'flame', memory: 'ram', cpu: 'cpu', disk: 'disk', gpu: 'gpu', power: 'battery', none: 'check' };

  return html`<div class="col gap-l">
    ${!result && !job.running && html`<div class="card"><${Empty} icon="bolt" title=${t('Şu an neden yavaş?', 'Why is it slow right now?')}
      text=${t('OptiCore sistemi 8 saniye dinler; işlemci, bellek, disk, ekran kartı ve ısıyı aynı anda ölçer ve yavaşlığın kaynağını, sorumlu uygulamalarla birlikte gösterir.',
        'OptiCore listens to the system for 8 seconds, measuring processor, memory, disk, graphics and heat at once, then names the source of the slowdown and the apps behind it.')}
      action=${html`<${Btn} kind="primary" size="lg" icon="bolt" onClick=${start}>${t('Teşhisi başlat', 'Start diagnosis')}<//>`} /></div>`}
    <${JobBar} job=${job.job} onCancel=${job.cancel} />
    ${result && html`
      <div class="card pad row gap-l">
        <div class="finding-ico" style=${{ width: '54px', height: '54px', borderRadius: '15px', background: result.bottleneck === 'none' ? 'var(--good-soft)' : 'var(--warn-soft)', color: result.bottleneck === 'none' ? 'var(--good)' : 'var(--warn)' }}>
          <${Icon} name=${tones[result.bottleneck] || 'bolt'} size="26" />
        </div>
        <div class="grow">
          <div class="up">${t('Teşhis', 'Diagnosis')} · ${t(`${result.seconds} sn ölçüm`, `${result.seconds}s measured`)}</div>
          <div style=${{ font: '650 21px var(--display)', marginTop: '3px' }}>${result.verdict}</div>
        </div>
        <${Btn} icon="refresh" onClick=${start}>${t('Yeniden ölç', 'Measure again')}<//>
      </div>
      <div class="grid c5">
        <div class="card pad"><${Stat} label=${t('İşlemci', 'Processor')} value=${num(result.averages.cpu)} unit="%" sub=${t('en yoğun çekirdek ', 'busiest core ') + pct(result.averages.maxCore)} /></div>
        <div class="card pad"><${Stat} label=${t('Bellek', 'Memory')} value=${num(result.averages.mem)} unit="%" sub=${num(result.averages.faults) + t(' sayfa/sn', ' pages/s')} /></div>
        <div class="card pad"><${Stat} label=${t('Disk', 'Disk')} value=${num(result.averages.disk)} unit="%" sub=${ms(result.averages.latency, 1) + t(' yanıt', ' response')} /></div>
        <div class="card pad"><${Stat} label=${t('Ekran kartı', 'Graphics')} value=${num(result.averages.gpu)} unit="%" /></div>
        <div class="card pad"><${Stat} label=${t('Hız', 'Speed')} value=${num(result.averages.mhz / 1000, 2)} unit="GHz" sub=${result.averages.temp != null ? temp(result.averages.temp) : null} /></div>
      </div>
      ${result.factors.length > 0 && html`<div class="card">
        ${result.factors.map((f, i) => html`<div key=${i} class=${cx('finding', f.severity)}>
          <div class="finding-ico"><${Icon} name=${tones[f.kind] || 'info'} /></div>
          <div class="grow">
            <h4>${f.title}</h4><p>${f.detail}</p>
            ${f.culprits.length > 0 && html`<div class="mt" style=${{ maxWidth: '520px' }}><${BarList} items=${f.culprits.map((c) => ({ label: c.name, value: c.value, right: c.text }))} /></div>`}
          </div>
        </div>`)}
      </div>`}
      <div class="grid c2">
        <${Card} title=${t('Ölçüm sırasında en çok işlemci kullananlar', 'Top processor users during the measurement')} icon="cpu">
          <${BarList} items=${result.topCpu.map((c) => ({ label: c.name, value: c.value, right: c.text }))} />
        <//>
        <${Card} title=${t('En çok bellek tutanlar', 'Top memory holders')} icon="ram">
          <${BarList} items=${result.topMemory.map((c) => ({ label: c.name, value: c.value, right: c.text, color: '#22d3ee' }))} />
        <//>
      </div>
      <div><${Btn} icon="activity" onClick=${() => go('processes')}>${t('İşlem yöneticisini aç', 'Open the process manager')}<//></div>`}
  </div>`;
}

function History() {
  const [hours, setHours] = useState(24);
  const health = useRpc('insights.history');
  const metrics = useRpc('metrics.history', { hours }, { deps: [hours] });
  const points = metrics.data || [];
  const labels = points.map((p) => (hours <= 24 ? clock(p.t) : dateTime(p.t)));
  return html`<div class="col gap-l">
    <${Card} title=${t('Sağlık puanı geçmişi', 'Health score history')} icon="trend" sub=${t('her tam analizde bir nokta', 'one point per full analysis')}>
      ${health.data === undefined ? html`<${Loading} />` : health.data.length < 2
        ? html`<${Empty} icon="trend" title=${t('Henüz yeterli veri yok', 'Not enough data yet')} text=${t('Tam analiz çalıştırdıkça puanın zaman içindeki seyri burada birikir.', 'As you run full analyses, the score\'s course over time builds up here.')} />`
        : html`<${LineChart} series=${[{ label: t('Sağlık puanı', 'Health score'), data: health.data.map((p) => p.score), color: '#7c6cff' }]} labels=${health.data.map((p) => dateTime(p.t))} max=${100} min=${0} height=${190} />`}
    <//>
    <${Card} title=${t('Kaynak kullanımı', 'Resource usage')} icon="chart"
      actions=${html`<${Tabs} value=${hours} onChange=${setHours} items=${[{ id: 1, label: t('1 saat', '1 hour') }, { id: 24, label: t('24 saat', '24 hours') }, { id: 168, label: t('7 gün', '7 days') }]} />`}>
      ${metrics.data === undefined ? html`<${Loading} />` : points.length < 3
        ? html`<${Empty} icon="chart" title=${t('Kayıt birikiyor', 'Recording')} text=${t('OptiCore çalışırken her dakika bir özet kaydeder. Birkaç dakika sonra grafik burada belirir.', 'While OptiCore runs it stores one summary per minute. The chart appears here after a few minutes.')} />`
        : html`<${LineChart} series=${[
            { label: t('İşlemci (ort.)', 'CPU (avg)'), data: points.map((p) => p.cpu), color: '#7c6cff' },
            { label: t('İşlemci (en yüksek)', 'CPU (peak)'), data: points.map((p) => p.cpuMax), color: '#fb7185' },
            { label: t('Bellek', 'Memory'), data: points.map((p) => p.mem), color: '#22d3ee' },
            { label: t('Disk', 'Disk'), data: points.map((p) => p.disk), color: '#fbbf24' },
          ]} labels=${labels} max=${100} format=${(v) => pct(v)} height=${230} area=${false} />`}
    <//>
  </div>`;
}

const BASE_ROWS = [
  ['cpuIdle', 'Boşta işlemci kullanımı', 'Idle processor usage', (v) => pct(v, 1), -1],
  ['memoryUsed', 'Kullanılan bellek', 'Memory in use', (v) => bytes(v), -1],
  ['processes', 'Çalışan işlem', 'Running processes', (v) => num(v), -1],
  ['threads', 'İş parçacığı', 'Threads', (v) => num(v), -1],
  ['systemFree', 'Sistem diskinde boş alan', 'Free space on the system drive', (v) => bytes(v), 1],
  ['healthScore', 'Sağlık puanı', 'Health score', (v) => num(v), 1],
];
const EXTRA_LABELS = {
  startupEnabled: ['Etkin başlangıç öğesi', 'Enabled startup items'],
  servicesRunning: ['Çalışan hizmet', 'Running services'],
  junkBytes: ['Temizlenebilir alan', 'Reclaimable space'],
};

function Compare() {
  const list = useRpc('insights.baselines');
  const job = useJob();
  const [label, setLabel] = useState('');
  const [a, setA] = useState(null);
  const [b, setB] = useState(null);
  const items = list.data || [];
  useEffect(() => {
    if (items.length >= 2 && (!a || !b)) { setA(items[items.length - 2].id); setB(items[items.length - 1].id); }
  }, [items.length]);

  const capture = () => act(async () => {
    await job.run('insights.baseline.capture', { label: label || t('Ölçüm', 'Measurement') + ' ' + (items.length + 1) });
    setLabel('');
    list.reload();
  }, t('Ölçüm kaydedildi', 'Measurement saved'));

  const A = items.find((x) => x.id === a), B = items.find((x) => x.id === b);
  const delta = (va, vb, fmt, better) => {
    if (va == null || vb == null) return '–';
    const d = vb - va;
    if (Math.abs(d) < 1e-9) return html`<span class="dim">=</span>`;
    const good = d * better > 0;
    return html`<span class=${good ? 'good' : 'bad'}>${d > 0 ? '+' : '−'}${fmt(Math.abs(d))}</span>`;
  };

  return html`<div class="col gap-l">
    <${Banner} tone="info" icon="scale">${t('Bir optimizasyondan önce ve sonra birer ölçüm alın; farkı tahminle değil sayılarla görün. En tutarlı sonuç için ölçümü bilgisayar boştayken ve benzer koşullarda (aynı açık uygulamalar) alın.',
      'Take one measurement before and one after an optimization and see the difference in numbers, not guesses. For consistent results measure while the PC is idle and under similar conditions (same apps open).')}<//>
    <div class="card pad row wrap">
      <input class="input grow" placeholder=${t('Ölçüm adı (ör. "Temizlikten önce")', 'Name (e.g. "Before cleanup")')} value=${label} onInput=${(e) => setLabel(e.target.value)} />
      <${Btn} kind="primary" icon="target" busy=${job.running} onClick=${capture}>${t('Yeni ölçüm al (10 sn)', 'Take a measurement (10s)')}<//>
    </div>
    <${JobBar} job=${job.job} />
    ${items.length < 2 ? html`<div class="card"><${Empty} icon="scale" title=${t('Karşılaştırma için iki ölçüm gerekir', 'Two measurements are needed to compare')} text=${t(`Şu an ${items.length} ölçüm var.`, `There ${items.length === 1 ? 'is 1 measurement' : 'are ' + items.length + ' measurements'} so far.`)} /></div>` : html`
      <${Card} title=${t('Karşılaştırma', 'Comparison')} icon="scale" flush>
        <div class="tbl-wrap"><table class="tbl">
          <thead><tr>
            <th>${t('Ölçüt', 'Metric')}</th>
            ${[[a, setA], [b, setB]].map(([v, set], i) => html`<th key=${i} class="r"><select class="select sm" value=${v} onChange=${(e) => set(e.target.value)}>
              ${items.map((x) => html`<option key=${x.id} value=${x.id}>${x.label} · ${dateTime(x.time)}</option>`)}</select></th>`)}
            <th class="r">${t('Fark', 'Change')}</th>
          </tr></thead>
          <tbody>
            ${A && B && BASE_ROWS.map(([key, tr, en, fmt, better]) => html`<tr key=${key}><td>${t(tr, en)}</td><td class="r">${fmt(A[key])}</td><td class="r">${fmt(B[key])}</td><td class="r b">${delta(A[key], B[key], fmt, better)}</td></tr>`)}
            ${A && B && Object.keys({ ...A.extra, ...B.extra }).map((key) => {
              const [tr, en] = EXTRA_LABELS[key] || [key, key];
              const fmt = key.endsWith('Bytes') ? bytes : (v) => num(v);
              return html`<tr key=${key}><td>${t(tr, en)}</td><td class="r">${A.extra[key] != null ? fmt(A.extra[key]) : '–'}</td><td class="r">${B.extra[key] != null ? fmt(B.extra[key]) : '–'}</td><td class="r b">${delta(A.extra[key], B.extra[key], fmt, -1)}</td></tr>`;
            })}
          </tbody>
        </table></div>
      <//>`}
    ${items.length > 0 && html`<${Card} title=${t('Kayıtlı ölçümler', 'Saved measurements')} icon="list" flush>
      ${[...items].reverse().map((x) => html`<div key=${x.id} class="item">
        <${Icon} name="target" size="16" class="dim" />
        <div class="grow"><div class="t">${x.label}</div><div class="s">${dateTime(x.time)} · ${t('çalışma süresi', 'uptime')} ${duration(x.uptimeSeconds)}</div></div>
        <span class="num muted small">${pct(x.cpuIdle, 1)} CPU · ${bytes(x.memoryUsed)}</span>
        <${Btn} size="sm" kind="ghost" icon="trash" onClick=${() => call('insights.baseline.delete', { id: x.id }).then(list.reload)} />
      </div>`)}
    <//>`}
  </div>`;
}

// ---------------------------------------------------------------- weekly report
const NoData = ({ text }) => html`<div class="small muted">${text || t('Bu hafta için veri yok.', 'No data for this week.')}</div>`;

/** Change against the previous week; `worseUp` says whether a rise is bad (CPU, boot time) or good (health score). */
function Delta({ now, prev, digits = 0, unit = '', worseUp = true }) {
  if (now == null || prev == null) return html`<span class="dim">${t('önceki hafta yok', 'no previous week')}</span>`;
  const d = now - prev;
  if (Math.abs(d) < Math.pow(10, -digits) / 2) return html`<span class="dim">${t('değişmedi', 'unchanged')}</span>`;
  const bad = worseUp ? d > 0 : d < 0;
  return html`<span class=${bad ? 'bad' : 'good'}>${d > 0 ? '+' : '−'}${num(Math.abs(d), digits)}${unit} ${t('geçen haftaya göre', 'vs last week')}</span>`;
}

function WeeklyBody({ r }) {
  const u = r.usage, h = r.health, b = r.boot, st = r.stability;
  return html`<div class="col gap-l">
    ${r.partial && html`<${Banner} tone="info" icon="clock">${t('Bu hafta henüz bitmedi; rapor şu ana kadarki veriyi kapsıyor.', 'This week is not over yet; the report covers the data up to now.')}<//>`}
    <div class="grid c4">
      <div class="card pad">${u.hasData
        ? html`<${Stat} label=${t('Ortalama işlemci', 'Average CPU')} value=${num(u.avgCpu, 1)} unit="%" sub=${html`<${Delta} now=${u.avgCpu} prev=${u.prevAvgCpu} digits=${1} />`} />`
        : html`<${Stat} label=${t('Ortalama işlemci', 'Average CPU')} value="–" sub=${t('ölçüm yok', 'no measurements')} />`}</div>
      <div class="card pad">${u.hasData
        ? html`<${Stat} label=${t('Ortalama bellek', 'Average memory')} value=${num(u.avgRam, 1)} unit="%" sub=${html`<${Delta} now=${u.avgRam} prev=${u.prevAvgRam} digits=${1} />`} />`
        : html`<${Stat} label=${t('Ortalama bellek', 'Average memory')} value="–" sub=${t('ölçüm yok', 'no measurements')} />`}</div>
      <div class="card pad">${h.hasData
        ? html`<${Stat} label=${t('Sağlık puanı', 'Health score')} value=${num(h.now)} sub=${html`<${Delta} now=${h.now} prev=${h.previous} worseUp=${false} />`} />`
        : html`<${Stat} label=${t('Sağlık puanı', 'Health score')} value="–" sub=${t('bu hafta tam analiz yapılmadı', 'no full analysis this week')} />`}</div>
      <div class="card pad">${b.hasData
        ? html`<${Stat} label=${t('Ortalama açılış süresi', 'Average boot time')} value=${num(b.avgSeconds, 1)} unit=${t('sn', 's')} sub=${html`<${Delta} now=${b.avgSeconds} prev=${b.prevAvgSeconds} digits=${1} />`} />`
        : html`<${Stat} label=${t('Ortalama açılış süresi', 'Average boot time')} value="–" sub=${b.denied ? t('Windows açılış izini yalnızca yönetici okuyabilir', 'Windows only lets administrators read the boot trace') : t('bu hafta açılış kaydı yok', 'no boots recorded this week')} />`}</div>
    </div>
    ${u.hasData && html`<div class="tiny dim">${t(`${num(u.minutes)} dakikalık ölçüme dayanır · en yüksek işlemci anı %${num(u.peakCpu)}`, `Based on ${num(u.minutes)} minutes of measurements · CPU peaked at ${num(u.peakCpu)}%`)}${u.maxTemp != null ? ' · ' + t('en yüksek sıcaklık ', 'peak temperature ') + temp(u.maxTemp) : ''}</div>`}

    <div class="grid c2">
      <${Card} title=${t('En çok kaynak kullanan 5 uygulama', 'Top 5 resource-heavy apps')} icon="activity" sub=${t('işlemci süresine göre', 'by processor time')}>
        ${r.apps.hasData ? html`<${BarList} items=${r.apps.top.map((a) => ({ label: a.name, value: a.cpuSeconds, right: `${duration(a.cpuSeconds)} · ${num(a.avgMemoryMb)} MB` }))} />` : html`<${NoData} text=${t('Uygulama kullanım kaydı yok.', 'No per-app usage was recorded.')} />`}
      <//>
      <${Card} title=${t('Boş disk alanı', 'Free disk space')} icon="disk">
        ${r.disk.hasData ? html`<div class="col" style=${{ gap: '10px' }}>${r.disk.drives.map((d) => html`<div key=${d.letter} class="row small">
          <b>${d.letter}:</b><span class="muted">${bytes(d.freeBytes)} ${t('boş / ', 'free of ')}${bytes(d.totalBytes)}</span>
          <span class=${cx('sp num', d.freeChangeBytes < 0 ? 'bad' : 'good')}>${d.freeChangeBytes < 0 ? '−' : '+'}${bytes(Math.abs(d.freeChangeBytes))}</span></div>`)}</div>` : html`<${NoData} text=${t('Bu hafta için disk ölçümü yok.', 'No disk measurements this week.')} />`}
      <//>
      <${Card} title=${t('Çökmeler ve mavi ekranlar', 'Crashes and blue screens')} icon="heart">
        ${st.hasData ? html`<${KV} rows=${[
          [t('Uygulama çökmesi', 'App crashes'), num(st.appCrashes)], [t('Yanıt vermeyen uygulama', 'App hangs'), num(st.appHangs)],
          [t('Mavi ekran', 'Blue screens'), num(st.blueScreens)], [t('Beklenmedik kapanma', 'Unexpected shutdowns'), num(st.unexpectedShutdowns)],
          [t('En çok çöken', 'Crashed most'), st.topApps.length ? st.topApps.join(', ') : null],
          [t('OptiCore çökmesi', 'OptiCore crashes'), num(st.opticoreCrashes)],
        ]} />` : html`<${NoData} text=${t('Windows olay günlüğü okunamadı; sayılar bilinmiyor (0 değil).', 'Windows\' event log could not be read; the numbers are unknown (not zero).')} />`}
      <//>
      <${Card} title=${t('OptiCore\'un yaptıkları', 'What OptiCore did')} icon="history">
        ${r.actions.hasData ? html`<div class="col" style=${{ gap: '6px' }}>
          <div class="small muted">${t(`${r.actions.count} işlem`, `${r.actions.count} action(s)`)}${r.actions.bytesFreed > 0 ? ' · ' + bytes(r.actions.bytesFreed) + t(' temizlendi', ' freed') : ''}</div>
          ${r.actions.items.map((a, i) => html`<div key=${i} class="row small"><span class="grow ell">${a.title}</span>${a.undone && html`<${Chip}>${t('Geri alındı', 'Undone')}<//>`}<span class="dim tiny">${dateTime(a.time)}</span></div>`)}
          <div><${Btn} size="sm" kind="ghost" onClick=${() => go('backup')}>${t('Geri Alma Merkezi', 'Undo Center')}<//></div>
        </div>` : html`<${NoData} text=${t('Bu hafta OptiCore sisteminizde değişiklik yapmadı.', 'OptiCore made no changes to your system this week.')} />`}
      <//>
    </div>

    <${Card} title=${t('Öneriler', 'Recommendations')} icon="bulb" sub=${t('Şu anki açık bulgulardan', 'from the findings that are open right now')}>
      ${r.recommendations.length ? r.recommendations.map((x) => html`<div key=${x.id} class="item" style=${{ alignItems: 'flex-start' }}>
        <div class="grow"><div class="t">${x.title}</div><div class="s">${x.detail}</div></div>
        ${x.route && html`<${Btn} size="sm" onClick=${() => go(x.route)}>${t('Aç', 'Open')}<//>`}
      </div>`) : html`<${NoData} text=${t('Şu an açık bir uyarı ya da kritik bulgu yok.', 'There are no open warnings or critical findings right now.')} />`}
    <//>
    <div class="tiny dim">${t('Bu rapor yalnızca OptiCore\'un bu bilgisayarda zaten tuttuğu verilerden hazırlanır; veri olmayan bölümlerde sayı uydurulmaz. Hiçbir şey gönderilmez.',
      'This report is built only from data OptiCore already keeps on this PC; sections without data show no invented numbers. Nothing is sent anywhere.')}</div>
  </div>`;
}

function Weekly({ initial }) {
  const list = useRpc('reports.weekly.list');
  const [id, setId] = useState(initial || null);
  const items = list.data || [];
  useEffect(() => { if (!id && items.length) setId(items[0].id); }, [items.length]);
  const report = useRpc('reports.weekly.get', { id }, { enabled: !!id, deps: [id] });

  const generate = (week) => act(async () => {
    const r = await call('reports.weekly.generate', { week });
    await list.reload();
    setId(r.id);
    if (id === r.id) report.reload();
  }, t('Rapor hazırlandı', 'Report generated'));

  return html`<div class="col gap-l">
    <div class="card pad row wrap">
      <${Icon} name="calendar" size="18" class="dim" />
      <div class="grow" style=${{ minWidth: '260px' }}>
        <div class="t b">${t('Haftalık rapor', 'Weekly report')}</div>
        <div class="small muted">${t('Her yeni haftanın ilk açılışında geçen haftanın raporu otomatik hazırlanır.', 'On the first run of each new week the report for the week that just ended is prepared automatically.')}</div>
      </div>
      ${items.length > 0 && html`<${Select} value=${id || ''} onChange=${setId} options=${items.map((x) => ({ value: x.id, label: `${x.id} · ${date(x.from)} – ${date(x.to)}${x.partial ? ' *' : ''}` }))} />`}
      <${Btn} icon="refresh" onClick=${() => generate('last')}>${t('Geçen haftayı oluştur', 'Generate last week')}<//>
      <${Btn} kind="primary" icon="refresh" onClick=${() => generate('current')}>${t('Şimdi oluştur', 'Generate now')}<//>
    </div>
    ${list.data === undefined ? html`<${Loading} lines=${6} />` : items.length === 0
      ? html`<div class="card"><${Empty} icon="calendar" title=${t('Henüz rapor yok', 'No report yet')} text=${t('"Şimdi oluştur" bu haftanın şu ana kadarki özetini hazırlar. OptiCore çalışmaya devam ettikçe veriler birikir.', '"Generate now" builds a summary of this week so far. Data accumulates while OptiCore keeps running.')} /></div>`
      : html`<${Async} state=${report}>${(r) => html`
        <div class="row gap-s wrap small muted"><${Chip} icon="calendar">${r.id}<//><span>${date(r.from)} – ${date(r.to)}</span><span>· ${t('hazırlandı', 'generated')} ${ago(r.generated)}</span></div>
        <${WeeklyBody} r=${r} />`}<//>`}
  </div>`;
}

export default function Insights({ sub }) {
  const main = (sub || '').split('/')[0];
  const [tab, setTab] = useState(TABS.includes(main) ? main : 'findings');
  useEffect(() => { if (TABS.includes(main)) setTab(main); }, [main]);
  return html`<${Page} title=${t('Performans Zekâsı', 'Performance Intelligence')}
    desc=${t('OptiCore\'un merkezi: ölçer, sorunu kanıtıyla gösterir, ne yapılacağını ve bunun neyi değiştireceğini söyler.', 'The core of OptiCore: it measures, shows each problem with its evidence, and says what to do and what that will change.')}>
    <div class="mb"><${Tabs} value=${tab} onChange=${(id) => { setTab(id); go('insights/' + id); }} items=${[
      { id: 'findings', label: t('Bulgular', 'Findings'), icon: 'bulb' },
      { id: 'live', label: t('Canlı teşhis', 'Live diagnosis'), icon: 'bolt' },
      { id: 'history', label: t('Geçmiş', 'History'), icon: 'trend' },
      { id: 'compare', label: t('Önce / Sonra', 'Before / After'), icon: 'scale' },
      { id: 'weekly', label: t('Haftalık rapor', 'Weekly report'), icon: 'calendar' },
    ]} /></div>
    ${tab === 'findings' ? html`<${Findings} />` : tab === 'live' ? html`<${Live} autostart=${sub === 'live'} />` : tab === 'history' ? html`<${History} />` : tab === 'weekly' ? html`<${Weekly} initial=${/^\d{4}-W\d{2}$/.test((sub || '').split('/')[1] || '') ? sub.split('/')[1] : null} />` : html`<${Compare} />`}
  <//>`;
}
