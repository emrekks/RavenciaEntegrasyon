// What a retry or a cancel answer tells the user (toast and notification history). Stopping a running job is a request:
// the external call it is in finishes first, so it is not announced as a finished cancel.
export function jobActionNotice({ verb, wasRunning, status, title }: { verb: 'retry' | 'cancel'; wasRunning: boolean; status: string; title: string }) {
  if (verb === 'retry') return { title: 'İşlem Yeniden Denenecek', message: `${title} yeniden kuyruğa alındı.`, tone: 'info' as const }
  if (wasRunning || status === 'LEASED') return { title: 'Durdurma İstendi', message: `${title} için durdurma istendi; sürmekte olan dış API çağrısı bitene kadar birkaç saniye sürebilir.`, tone: 'info' as const }
  return { title: 'İşlem İptal Edildi', message: `${title} iptal edildi.`, tone: 'success' as const }
}
