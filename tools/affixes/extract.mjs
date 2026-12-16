// Read-only PoE2 bundle extractor. Only decode known fields with a verified row width.
import fs from 'node:fs'
import path from 'node:path'
import { FileLoader } from 'pathofexile-dat/bundles.js'
import { readDatFile, getHeaderLength, readColumn } from 'pathofexile-dat/dat.js'

const [source, out] = process.argv.slice(2)
const json = name => JSON.parse(fs.readFileSync(path.join(import.meta.dirname, name + '.json')))
const layouts = [json('current'), json('legacy')]
const packed = source.toLowerCase().endsWith('.ggpk')
const fd = packed ? fs.openSync(source, 'r') : null
const directory = new Map()
function read(pos, size) {
    if (!Number.isSafeInteger(pos) || pos < 0 || size < 0 || size > 512 * 1024 * 1024)
        throw Error('Invalid GGPK range')
    const bytes = Buffer.alloc(size)
    if (fs.readSync(fd, bytes, 0, size, pos) !== size) throw Error('Truncated GGPK')
    return bytes
}
function offset(buf, pos) { return Number(buf.readBigUInt64LE(pos)) }
function record(pos, width) {
    const h = read(pos, 16)
    const type = h.toString('ascii', 4, 8)
    if (!['PDIR', 'FILE'].includes(type)) throw Error('Unsupported GGPK node')
    const length = h.readUInt32LE(8) * width
    if (!length || length > 4096) throw Error('Invalid GGPK name')
    const start = pos + (type === 'PDIR' ? 48 : 44)
    const raw = read(start, length)
    const name = width === 2 ? raw.toString('utf16le') :
        Array.from({length: length / 4}, (_, i) => String.fromCodePoint(raw.readUInt32LE(i*4))).join('')
    return {name: name.replace(/\0+$/, '').toLowerCase(), type, start: start + length,
        size: h.readUInt32LE(0) - (start + length - pos), count: h.readUInt32LE(12)}
}
function packedBundle(name) {
    const header = read(0, 20)
    if (header.toString('ascii', 4, 8) !== 'GGPK') throw Error('Invalid GGPK header')
    const version = header.readUInt32LE(8)
    if (![2, 3, 4].includes(version)) throw Error('Unknown GGPK version ' + version)
    const width = version === 4 ? 4 : 2
    let node = record(offset(header, 12), width)
    for (const part of ['bundles2', ...name.toLowerCase().split('/')]) {
        if (node.type !== 'PDIR' || node.count > 200000) throw Error('Invalid GGPK directory')
        if (!directory.has(node.start)) {
            const children = new Map()
            const entries = read(node.start, node.count * 12)
            for (let i = 0; i < node.count; i++) {
                const child = record(offset(entries, i*12 + 4), width)
                children.set(child.name, child)
            }
            directory.set(node.start, children)
        }
        node = directory.get(node.start).get(part)
        if (!node) throw Error('GGPK entry missing: ' + part)
    }
    if (node.type !== 'FILE') throw Error('Expected GGPK file')
    return read(node.start, node.size)
}
const bundles = new Map()
const files = await FileLoader.create({fetchFile(name) {
    if (path.isAbsolute(name) || name.includes('..') || name.includes(':')) throw Error('Invalid bundle path')
    if (!bundles.has(name)) {
        const root = path.dirname(source)
        const nested = path.join(root, name)
        bundles.set(name, packed ? packedBundle(name) : fs.readFileSync(fs.existsSync(nested) ?
            nested : path.join(root, name.replaceAll('/', '@'))))
    }
    return bundles.get(name)
}})
function headers(table, dat) {
    let offset = 0
    const columns = new Map()
    for (const c of table.columns) {
        const t = c.type
        const type = {array:c.array, interval:c.interval, string:t==='string', boolean:t==='bool'}
        if (['i32','u32','u16','enumrow'].includes(t))
            type.integer = {size:t==='u16'?2:4, unsigned:t.startsWith('u')}
        if (['row','foreignrow'].includes(t)) type.key = {foreign:t==='foreignrow'}
        const header = {name:c.name, offset, type}
        columns.set(c.name, header)
        offset += getHeaderLength(header, dat)
    }
    return offset === dat.rowLength ? columns : null
}
fs.mkdirSync(out, {recursive:true})
for (const {name,columns} of json('config').tables) {
    const dat = readDatFile('.datc64', await files.getFileContents('Data/Balance/' + name + '.datc64'))
    const candidates = layouts.map(s => headers(s.tables.find(t => t.name === name), dat)).filter(Boolean)
    if (!candidates.length) throw Error(name + ': unsupported row width ' + dat.rowLength)
    const rows = Array.from({length:dat.rowCount}, (_, _index) => ({_index}))
    for (const col of columns) {
        const header = candidates[0].get(col)
        if (candidates.some(c => c.get(col).offset !== header.offset)) throw Error('Ambiguous field ' + col)
        const values = readColumn(header, dat)
        rows.forEach((row,i) => row[col] = values[i])
    }
    fs.writeFileSync(path.join(out, name + '.json'), JSON.stringify(rows))
}
for (const name of ['stat_descriptions','map_stat_descriptions']) {
    const data = await files.tryGetFileContents('Data/StatDescriptions/' + name + '.csd')
    if (!data) throw Error('Missing description file: ' + name)
    fs.writeFileSync(path.join(out,name+'.csd'), data)
}
if (fd !== null) fs.closeSync(fd)
