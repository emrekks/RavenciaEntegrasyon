import { formatIstanbul, istanbulDateKey, toDate } from '../../shared/format-date'

// The times and the counted words of the Yönet window, with the endings Turkish puts on a number as it is read.

export const count = (value: number) => value.toLocaleString('tr-TR')

const day = 86_400_000
/** "09:28" today, "dün 17:30", else "16.10", with its year when it is another one. */
export function whenText(value: string, now = new Date()) {
  const [at, today] = [istanbulDateKey(value), istanbulDateKey(now)]
  const time = formatIstanbul(value, { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
  if (at === today) return time
  if (at === istanbulDateKey(now.getTime() - day)) return `dün ${time}`
  const [year, month, date] = at.split('-')
  return `${date}.${month}${year === today.slice(0, 4) ? '' : `.${year}`}`
}

const ones = ['sıfır', 'bir', 'iki', 'üç', 'dört', 'beş', 'altı', 'yedi', 'sekiz', 'dokuz']
const tens = ['', 'on', 'yirmi', 'otuz', 'kırk', 'elli', 'altmış', 'yetmiş', 'seksen', 'doksan']
/** The last word a whole number is read with: 214 is "dört", 40 "kırk", 300 "yüz". */
const lastWord = (value: number) => value % 10 ? ones[value % 10] : value % 100 ? tens[value % 100 / 10] : value % 1000 ? 'yüz' : value % 1_000_000 ? 'bin' : value ? 'milyon' : 'sıfır'
const months = ['Ocak', 'Şubat', 'Mart', 'Nisan', 'Mayıs', 'Haziran', 'Temmuz', 'Ağustos', 'Eylül', 'Ekim', 'Kasım', 'Aralık']
const lastVowel = (word: string) => [...word.toLocaleLowerCase('tr-TR')].findLast(letter => 'aeıioöuü'.includes(letter))!
const narrow: Record<string, string> = { a: 'ı', ı: 'ı', e: 'i', i: 'i', o: 'u', u: 'u', ö: 'ü', ü: 'ü' }

/** "02:14’ten" (from) and "09:41’de" (at): by the minutes as they are read, by the hour when it is full. */
export function suffixed(when: string, ending: 'from' | 'at') {
  const clock = /(\d{2}):(\d{2})$/.exec(when)
  const date = /^(\d{2})\.(\d{2})(\.\d{4})?$/.exec(when)
  const text = date ? `${Number(date[1])} ${months[Number(date[2]) - 1]}${date[3] ? ` ${date[3].slice(1)}` : ''}` : when
  const word = clock ? lastWord(Number(clock[2]) || Number(clock[1])) : date?.[3] ? lastWord(Number(date[3].slice(1))) : date ? months[Number(date[2]) - 1] : when
  const open = 'aıou'.includes(lastVowel(word)) ? 'a' : 'e'
  return `${text}’${'fstkçşhp'.includes(word.at(-1)!) ? 't' : 'd'}${open}${ending === 'from' ? 'n' : ''}`
}

/** "dün 02:14’ten beri" */
export const sinceText = (value: string, now = new Date()) => `${suffixed(whenText(value, now), 'from')} beri`
/** The same at the start of a line, where a bare time of today says so: "Bugün 08:40’tan beri". */
export function sinceLine(value: string, now = new Date()) {
  if (!toDate(value)) return ''
  const text = sinceText(value, now)
  return /^\d{2}:/.test(text) ? `Bugün ${text}` : text.charAt(0).toLocaleUpperCase('tr-TR') + text.slice(1)
}

/** "4’ü", "2’si": so many of them. */
export function partOf(value: number) {
  const word = lastWord(value)
  const vowel = narrow[lastVowel(word)]
  return `${count(value)}’${'aeıioöuü'.includes(word.at(-1)!) ? 's' : ''}${vowel}`
}
/** "3’ünü", "2’sini": so many of them, as an object. */
export const listed = (value: number) => { const part = partOf(value); return `${part}n${part.at(-1)}` }
