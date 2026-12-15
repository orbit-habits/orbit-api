const thematic = /^(?:-[ \t]*){3,}$|^(?:\*[ \t]*){3,}$|^(?:_[ \t]*){3,}$/
const listItem = /^([-*+]|\d{1,9}[.)])(?=[ \t]|$)/

function dropSpaces(text, col, max) {
  let pos = 0, sp = 0
  for (; sp < max && pos < text.length; pos++) {
    if (text[pos] === ' ') { col++; sp++; continue }
    if (text[pos] !== '\t') break
    const w = 4 - (col % 4)
    if (sp + w > max) return [' '.repeat(w - (max - sp)) + text.slice(pos + 1), col + max - sp, max]
    col += w; sp += w
  }
  return [text.slice(pos), col, sp]
}

export function markdownFences(markdown) {
  const lines = markdown.split(/\r?\n/)
  if (lines.at(-1) === '') lines.pop()
  const fences = [], boxes = []
  let fence = null
  for (let i = 0; i < lines.length; i++) {
    let text = lines[i], col = 0, keep = 0
    for (const box of boxes) {
      const [rest, c1, sp] = dropSpaces(text, col, box.quote ? 4 : box.indent)
      if (box.quote) { if (sp > 3 || rest[0] !== '>') break; [text, col] = dropSpaces(rest.slice(1), c1 + 1, 1) }
      else if (/^[ \t]*$/.test(text)) { if (box.blank) break; [text, col] = [rest, c1] }
      else { if (sp < box.indent) break; text = rest; col = c1; box.blank = false }
      keep++
    }
    if (fence && keep < boxes.length) fence = null
    boxes.length = keep
    if (fence) {
      const [rest, , sp] = dropSpaces(text, col, 4), end = sp <= 3 && rest.match(/^(```+|~~~+)[ \t]*$/)
      if (end && end[1][0] === fence.char && end[1].length >= fence.len) fence = null
      else fence.source += `${dropSpaces(text, col, fence.indent)[0]}\n`
      continue
    }
    let sp = 0, rest = text, c1 = col
    while (([rest, c1, sp] = dropSpaces(text, col, 4))[2] < 4) {
      if (rest[0] === '>') { boxes.push({ quote: true }); [text, col] = dropSpaces(rest.slice(1), c1 + 1, 1); continue }
      const hit = !thematic.test(rest) && rest.match(listItem)
      if (!hit) { text = rest; col = c1; break }
      const mark = hit[1], after = rest.slice(mark.length), c2 = c1 + mark.length
      if (/^[ \t]*$/.test(after)) { boxes.push({ indent: sp + mark.length + 1, blank: true }); text = ''; sp = 0; break }
      const pad = dropSpaces(after, c2, 5)[2], take = pad > 4 ? 1 : pad
      boxes.push({ indent: sp + mark.length + take }); [text, col] = dropSpaces(after, c2, take)
    }
    const open = sp <= 3 && text.match(/^(```+|~~~+)(.*)$/)
    if (open && (open[1][0] !== '`' || !open[2].includes('`'))) {
      fences.push((fence = { line: i + 1, info: open[2].replace(/^[ \t]+|[ \t]+$/g, ''), source: '', char: open[1][0], len: open[1].length, indent: sp }))
    }
  }
  return fences.map(({ line, info, source }) => ({ line, info, source }))
}
