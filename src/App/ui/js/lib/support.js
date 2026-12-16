// "Report a problem": the engine writes one zip locally, then this opens Explorer on it and a prefilled GitHub issue page.
// Nothing is uploaded by OptiCore: the user attaches the file to the issue by hand.
import { call, t } from './core.js';

export const ISSUES_URL = 'https://github.com/mirsaidsahin/OptiCore/issues/new';

function issueBody(r, fileName) {
  return [
    t('## Ne oldu?', '## What happened?'),
    t('(Lütfen ne yapmaya çalıştığınızı ve ne olduğunu kısaca anlatın.)', '(Please describe what you were doing and what went wrong.)'),
    '',
    t('## Ne olmasını beklerdiniz?', '## What did you expect?'),
    '',
    t('## Ortam', '## Environment'),
    `- OptiCore: ${r.version}`,
    `- Windows: ${r.os}`,
    `- ${t('Yönetici olarak çalışıyor', 'Running as administrator')}: ${r.elevated ? t('evet', 'yes') : t('hayır', 'no')}`,
    '',
    t('## Ek dosya', '## Attachment'),
    t(`Masaüstünüzdeki \`${fileName}\` dosyasını bu pencerenin üzerine sürükleyip bırakın (Gezgin sizin için açıldı). Dosyada kullanıcı adınız, profil klasörünüz ve bilgisayar adınız yer almaz; yüklemeden önce içine bakabilirsiniz.`,
      `Drag \`${fileName}\` from your Desktop onto this text box (Explorer was opened for you). The file contains no user name, profile folder or computer name; you can look inside before uploading.`),
  ].join('\n');
}

/** Creates the report zip, shows it in Explorer and opens the new-issue page. Returns the engine's answer ({path, ...}). */
export async function reportProblem() {
  const r = await call('support.createReport', {});
  const fileName = r.path.split('\\').pop();
  await call('shell.reveal', { path: r.path }).catch(() => {});
  const url = `${ISSUES_URL}?title=${encodeURIComponent(t('Sorun bildirimi', 'Problem report') + ` (OptiCore ${r.version})`)}&body=${encodeURIComponent(issueBody(r, fileName))}`;
  await call('shell.open', { url }).catch(() => {});
  return r;
}
