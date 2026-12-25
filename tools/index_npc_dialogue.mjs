// 只读索引中文版 ROM 的脚本归档、ARM9 正文与选择调用点。
import { closeSync, openSync, readSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const npcMessages = new Set(JSON.parse(readFileSync(new URL(
    '../src/host/NativeGame/Resources/npc-dialogue-all.json', import.meta.url), 'utf8'))
    .messages.map(message => Number(message.id)));

const scriptCommands = new Set([
    'ScriptChange', 'OverrideMsg', 'MsgCall', 'MsgCallS', 'MsgCallCenter', 'MsgCallCenterS',
    'MsgCallMultiLine', 'ChangeMsgMode', '_M', '_N', 'NpcSetMsg', 'NpcSetFunc', 'NpcClearFunc',
    'RunSMA', 'RunWaitEndSMA', 'IsEndSMA', 'WaitLoopSMA',
]);

const entryPoints = {
    '02035084': '地图脚本正文处理器',
    '02034FD4': '另一地图脚本正文处理器',
    '02035178': '地图脚本正文处理器包装（默认值 1）',
    '0203519C': '地图脚本正文处理器包装（默认值 0）',
    '020351C0': 'MsgCallMultiLine 地图脚本正文',
    '02035270': 'MsgCallCenter 地图脚本居中正文',
    '02035328': 'MsgCallCenterS 地图脚本居中正文',
    '02035B54': 'NpcSetMsg',
    '02035B90': 'NpcSetFunc',
    '02035BCC': 'NpcClearFunc',
    '02036E28': 'RunSMA',
    '02036D1C': 'RunWaitEndSMA',
    '0203C0D8': '普通对白（消息 ID）',
    '0203C160': '提问（消息 ID）',
    '0203C2F8': '是非选择',
    '02040428': '战车列表',
    '020457E0': '编号选项及显示掩码',
    '02045898': '七参数选项',
    '020458DC': '禁止取消的七参数选项',
    '02045920': '检查原版忙碌状态的七参数选项',
    '0205C498': '原版确认等待',
    '0205CA40': '原版选择及初始光标',
    '0205CC20': '正文直绘',
    '0205CC94': '原版选项渲染',
    '0205CEA8': '系统消息（编号、模式）',
    '0205CF14': '系统消息解释器',
    '0206FC38': '公共正文（消息对象、布局、追加、等待、时长）',
    '0206F5F0': '多行直绘正文',
    '0206F8E8': '居中直绘正文',
};

const [romPath, arm9Directory, outputPath] = process.argv.slice(2);
if (!romPath || !arm9Directory || !outputPath) {
    throw new Error('用法: node tools/index_npc_dialogue.mjs ROM ARM9目录 输出JSON');
}

const rom = openSync(romPath, 'r');
function read(offset, length) {
    const bytes = Buffer.alloc(length);
    if (readSync(rom, bytes, 0, length, offset) !== length) throw new Error('ROM 文件不完整');
    return bytes;
}

const arm9Header = read(0, 0x30);
const loadAddress = arm9Header.readUInt32LE(0x28);
const arm9 = read(arm9Header.readUInt32LE(0x20), arm9Header.readUInt32LE(0x2c));
const crcTableOffset = 0x020E4D68 - loadAddress;

function messageKey(name) {
    if (crcTableOffset < 0 || crcTableOffset + 1024 > arm9.length ||
        arm9.readUInt32LE(crcTableOffset + 4) !== 0x77073096) return null;
    let crc = 0xffffffff;
    for (const byte of Buffer.from(name, 'latin1'))
        crc = (crc >>> 8) ^ arm9.readUInt32LE(crcTableOffset + ((crc ^ byte) & 255) * 4);
    return (crc ^ 0xffffffff) >>> 0;
}

function readScriptBindings() {
    const start = 0x020FC730 - loadAddress;
    const limit = 0x020FCD78 - loadAddress;
    function stringAt(address) {
        const start = address - loadAddress;
        if (start < 0 || start >= arm9.length) return null;
        const end = arm9.indexOf(0, start);
        if (end < start || end - start > 80) return null;
        const value = arm9.toString('latin1', start, end);
        return /^[ -~]*$/.test(value) ? value : null;
    }
    const bindings = [];
    if (start < 0 || start + 12 > arm9.length) return bindings;
    for (let row = start; row + 12 <= Math.min(limit, arm9.length); row += 12) {
        const signature = stringAt(arm9.readUInt32LE(row));
        const handler = arm9.readUInt32LE(row + 4);
        const name = stringAt(arm9.readUInt32LE(row + 8));
        if (signature === null || !name || handler < loadAddress || handler >= loadAddress + arm9.length) continue;
        if (scriptCommands.has(name)) bindings.push({ name, signature, handler: hex(handler & ~1), table: hex(loadAddress + row) });
    }
    return bindings;
}

function hex(value) {
    return '0x' + (value >>> 0).toString(16).toUpperCase().padStart(8, '0');
}

// Squirrel 32 位闭包流的分段标记。先完整校验成员，再输出函数和调用。
function readNut(blob) {
    let cursor = 10;
    function take(size) {
        if (size > blob.length - cursor) throw new Error('NUT 数据越界');
        const bytes = blob.subarray(cursor, cursor + size);
        cursor += size;
        return bytes;
    }
    const word = () => take(4).readUInt32LE();
    function expect(tag) {
        const offset = cursor;
        if (take(4).toString('ascii') !== tag) throw new Error('NUT 缺少 ' + tag + ' @ ' + offset);
    }
    function value() {
        const type = word();
        switch (type & 0xff) {
        case 0x01: return null;
        case 0x02: return word();
        case 0x04: return take(4).readFloatLE();
        case 0x08: return word() !== 0;
        case 0x10: return take(word()).toString('latin1');
        default: throw new Error('NUT 对象类型未支持 ' + hex(type));
        }
    }
    const functions = [];
    function prototype(depth) {
        if (depth > 64) throw new Error('NUT 函数嵌套过深');
        expect('TRAP');
        const source = value(), name = value();
        expect('TRAP');
        const counts = Array.from({ length: 8 }, word);
        if (counts.some(count => count > blob.length)) throw new Error('NUT 段计数越界');
        const [literalCount, parameterCount, outerCount, localCount, lineCount, defaultCount, instructionCount, childCount] = counts;
        expect('TRAP');
        const literals = Array.from({ length: literalCount }, value);
        expect('TRAP');
        for (let index = 0; index < parameterCount; index++) value();
        expect('TRAP');
        for (let index = 0; index < outerCount; index++) { word(); value(); value(); }
        expect('TRAP');
        for (let index = 0; index < localCount; index++) { value(); take(12); }
        expect('TRAP');
        take(lineCount * 8);
        expect('TRAP');
        take(defaultCount * 4);
        expect('TRAP');
        const instructionOffset = cursor;
        const instructions = take(instructionCount * 8);
        functions.push({ source, name, calls: scriptCalls(literals, instructions, instructionOffset) });
        expect('TRAP');
        for (let index = 0; index < childCount; index++) prototype(depth + 1);
        take(9);
    }
    prototype(0);
    expect('LIAT');
    if (cursor !== blob.length) throw new Error('NUT 尾部长度不符');
    return functions;
}

function scriptCalls(literals, instructions, instructionOffset) {
    const calls = [];
    let pending;
    const registers = new Map();
    for (let offset = 0; offset < instructions.length; offset += 8) {
        const argument = instructions.readUInt32LE(offset);
        const [opcode, target, receiver, count] = instructions.subarray(offset + 4, offset + 8);
        if (opcode === 0x08 && scriptCommands.has(literals[argument])) {
            registers.clear();
            pending = { name: literals[argument], target, receiver: count };
        } else if (opcode === 0x01 || opcode === 0x02 || opcode === 0x04) {
            registers.set(target, opcode === 0x02 ? argument : literals[argument]);
            if (opcode === 0x04) registers.set(receiver, literals[count]);
        } else if ((opcode === 0x05 || opcode === 0x06) && pending?.target === argument &&
            pending.receiver === receiver && count > 0) {
            const args = Array.from({ length: count - 1 }, (_, index) => registers.get(receiver + index + 1) ?? null);
            const sourceId = ['_M', '_N', 'MsgCallS', 'MsgCallCenterS'].includes(pending.name) ? args[0] :
                ['MsgCall', 'MsgCallCenter', 'MsgCallMultiLine'].includes(pending.name) && typeof args[0] === 'string' ?
                    messageKey(args[0]) : null;
            calls.push({ offset: instructionOffset + offset, command: pending.name, args,
                ...(typeof sourceId === 'number' ? { messageKey: hex(sourceId) } : {}),
                ...(typeof sourceId === 'number' && npcMessages.has(sourceId) ? { npcMessageId: hex(sourceId) } : {}) });
            pending = undefined;
            registers.clear();
        } else if (opcode !== 0x00) {
            // 不跨越分支、动态计算或其他调用推断实参。
            pending = undefined;
            registers.clear();
        }
    }
    return calls;
}

function readNpcRecords(blob) {
    const chunks = new Map();
    for (let offset = 0; offset + 8 <= blob.length;) {
        const kind = blob.toString('ascii', offset, offset + 4);
        const length = blob.readUInt32LE(offset + 4);
        offset += 8;
        if (length > blob.length - offset) return { error: 'NPC 块长度越界' };
        chunks.set(kind, { offset, data: blob.subarray(offset, offset + length) });
        offset += length;
    }
    const npct = chunks.get('NPCT'), tcrc = chunks.get('TCRC'), text = chunks.get('TEXT');
    if (!tcrc || !text || (npct && npct.data.length % 32 !== 0) || tcrc.data.length % 8 !== 0)
        return { error: '缺少可识别的 NPCT / TCRC / TEXT 布局' };
    const idsByOffset = new Map();
    for (let offset = 0; offset < tcrc.data.length; offset += 8) {
        const textOffset = tcrc.data.readUInt32LE(offset + 4);
        if (!idsByOffset.has(textOffset)) idsByOffset.set(textOffset, []);
        idsByOffset.get(textOffset).push(hex(tcrc.data.readUInt32LE(offset)));
    }
    const messages = [...idsByOffset].map(([textOffset, ids]) => ({ textOffset, ids }));
    const records = [];
    for (let offset = 0; npct && offset < npct.data.length; offset += 32) {
        const bytes = npct.data.subarray(offset, offset + 32);
        if (bytes.every(byte => byte === 0)) continue;
        const terminator = bytes.subarray(8, 24).indexOf(0);
        const name = bytes.toString('latin1', 8, terminator < 0 ? 24 : 8 + terminator);
        const flags = bytes.readUInt32LE(4), textOffset = bytes.readUInt32LE(24);
        records.push({ npcIndex: offset / 32, offset: npct.offset + offset, flags: hex(flags),
            ...(name ? { callback: name } : {}),
            ...(textOffset !== 0xffffffff ? { textOffset, validTextOffset: textOffset < text.data.length && textOffset % 2 === 0,
                ...(idsByOffset.has(textOffset) ? { messageIds: idsByOffset.get(textOffset) } : {}) } : {}) });
    }
    return { records, messages };
}

// FUN_020BF4B8 定位两张表。FUN_020BF7A4 按帧触发 8 字节记录并解释 4 字节指令。
function readSma(blob) {
    if (blob.length < 0x1c) return { error: 'SMA 头部不完整' };
    const eventCount = blob.readUInt16LE(0x10);
    const instructionOffset = 0x1c + eventCount * 8;
    if (instructionOffset > blob.length || (blob.length - instructionOffset) % 4 !== 0)
        return { error: 'SMA 表长度不符', eventCount, instructionOffset };
    const events = Array.from({ length: eventCount }, (_, index) => {
        const offset = 0x1c + index * 8;
        const value = blob.readUInt32LE(offset);
        return { offset, value: hex(value), flags: blob.readUInt16LE(offset + 4),
            frame: blob.readUInt16LE(offset + 6), endEvents: (value & 1) !== 0 };
    });
    const instructions = [];
    for (let offset = instructionOffset; offset < blob.length; offset += 4) {
        const opcode = blob.readInt8(offset), flags = blob[offset + 1], operand = blob.readUInt16LE(offset + 2);
        let behavior;
        if (opcode === -99 && flags === 0) behavior = '设置对象 +0x8C';
        else if (opcode === -99 && flags === 1) behavior = '设置 SMA 状态 +0x14';
        else if ((flags & 4) !== 0) behavior = '等待对象状态并结束指令推进';
        else if (opcode === 0 && flags === 0 && operand === 0) behavior = '空记录，继续推进';
        else behavior = '对象动作或时长，动作编号含义待核实';
        instructions.push({ offset, opcode, flags, operand, behavior });
    }
    return { eventCount, instructionOffset, events, instructions };
}

function unpackMapMember(blob) {
    if (blob.length < 20 || blob.toString('ascii', 0, 4) !== 'CHNK' || blob[16] !== 0x11) return null;
    const length = blob.readUIntLE(17, 3);
    if (!length || length > 64 * 1024 * 1024 || length !== blob.readUInt32LE(4)) return null;
    const output = Buffer.alloc(length);
    let readOffset = 20, written = 0;
    function byte() {
        if (readOffset >= blob.length) throw new Error('地图压缩流中断');
        return blob[readOffset++];
    }
    while (written < length) {
        const flags = byte();
        for (let mask = 0x80; mask && written < length; mask >>= 1) {
            if (!(flags & mask)) { output[written++] = byte(); continue; }
            const first = byte(), second = byte();
            let count = (first >> 4) + 1, next = first;
            let low = second;
            if (count === 1) {
                count = ((first & 15) << 4) + (second >> 4) + 0x11;
                next = second;
                low = byte();
            } else if (count === 2) {
                next = byte();
                count = ((first & 15) << 12) + (second << 4) + (next >> 4) + 0x111;
                low = byte();
            }
            const distance = ((next & 15) << 8) + low + 1;
            if (distance > written || count > length - written) throw new Error('地图压缩回引越界');
            while (count--) { output[written] = output[written - distance]; written++; }
        }
    }
    return output;
}

function linkScripts(archives) {
    const functions = new Map();
    const npcArchive = archives.find(archive => archive.path.toLowerCase() === '/xls/npc/pack_data.pak');
    const npcByArea = new Map((npcArchive?.members ?? []).filter(member => /\.msg$/i.test(member.name ?? ''))
        .map(member => [member.name.slice(0, -4).toUpperCase(), member]));
    for (const archive of archives) for (const member of archive.members ?? []) {
        for (const fn of member.nut ?? []) {
            if (typeof fn.name !== 'string' || !/^[A-Za-z][\w]{4,}$/.test(fn.name) || fn.name === 'main') continue;
            if (!functions.has(fn.name)) functions.set(fn.name, []);
            functions.get(fn.name).push({ archive: archive.path, member: member.index, name: member.name, source: fn.source });
        }
    }
    const archiveByPath = new Map(archives.map(archive => [archive.path.toLowerCase(), archive]));
    for (const archive of archives) for (const member of archive.members ?? []) {
        for (const npc of member.npc?.records ?? []) {
            if (npc.callback && functions.has(npc.callback)) npc.nutFunctions = functions.get(npc.callback);
        }
        for (const fn of member.nut ?? []) for (const call of fn.calls) {
            const path = call.args[0];
            if (typeof path !== 'string' || !/^\/script\/sma\/.*\.sma$/i.test(path)) continue;
            const matched = archiveByPath.get((path.slice(0, path.lastIndexOf('/') + 1) + 'pack_data.pak').toLowerCase());
            if (matched) {
                call.smaArchive = matched.path;
                const filename = path.slice(path.lastIndexOf('/') + 1).toLowerCase();
                const sma = matched.members?.find(member => member.name?.toLowerCase() === filename);
                if (sma) call.smaMember = sma.index;
            }
        }
        if (!/^\/(SubMap|EVENT|World)\//i.test(archive.path) || !member.header.startsWith('43484e4b')) continue;
        const area = /^(EVE\d{2}|[A-Z]\d{2})(?:[A-Z]\d{2})*\.MOG$/i.exec(member.name ?? '')?.[1]?.toUpperCase();
        const npc = npcByArea.get(area);
        if (npc) member.npcAreaNameMatch = { archive: npcArchive.path, member: npc.index, name: npc.name };
        try {
            const unpacked = unpackMapMember(read(archive.offset + member.offset, member.size));
            if (!unpacked) continue;
            member.unpackedSize = unpacked.length;
            const bindings = [];
            const strings = unpacked.toString('latin1');
            for (const match of strings.matchAll(/[A-Za-z][\w]{4,}(?=\x00)/g)) {
                const name = match[0];
                if (functions.has(name)) bindings.push({ offset: match.index, name, functions: functions.get(name) });
            }
            if (bindings.length) member.nutNameMatches = bindings;
        } catch (error) { member.unpackError = error.message; }
    }
}

// FUN_020D0BC8 从头部 +6 指向的根节点开始匹配路径。边的低位区分成员和子节点。
function readMemberNames(header, count) {
    const names = new Map();
    const active = new Set();
    function visit(offset, prefix) {
        if (offset < 8 || offset + 2 > header.length || active.has(offset) || active.size > 256)
            throw new Error('PAK 名称树节点无效');
        active.add(offset);
        const edges = header.readUInt16LE(offset);
        if (offset + 2 + edges * 4 > header.length) throw new Error('PAK 名称树边越界');
        for (let index = 0; index < edges; index++) {
            const edge = offset + 2 + index * 4;
            const fragment = header.readUInt16LE(edge), destination = header.readUInt16LE(edge + 2);
            const end = header.indexOf(0, fragment);
            if (fragment < 8 || end === -1) throw new Error('PAK 名称片段无效');
            const path = prefix + header.toString('latin1', fragment, end);
            if (destination & 1) {
                const member = destination >>> 1;
                if (member >= count || names.has(member)) throw new Error('PAK 名称树成员编号无效');
                names.set(member, path);
            } else visit(destination >>> 1, path);
        }
        active.delete(offset);
    }
    if (count) visit(header.readUInt16LE(6), '');
    return names;
}

function readArchives() {
    const header = read(0, 0x50);
    const names = read(header.readUInt32LE(0x40), header.readUInt32LE(0x44));
    const allocation = read(header.readUInt32LE(0x48), header.readUInt32LE(0x4c));
    const archives = [];
    function visit(directory, prefix) {
        let cursor = names.readUInt32LE(directory * 8);
        let fileId = names.readUInt16LE(directory * 8 + 4);
        while (names[cursor]) {
            const flags = names[cursor++];
            const length = flags & 127;
            const path = prefix + '/' + names.toString('ascii', cursor, cursor + length);
            cursor += length;
            if (flags & 128) {
                visit(names.readUInt16LE(cursor) & 4095, path);
                cursor += 2;
                continue;
            }
            if (/^\/(Script|EVENT|SubMap|World)\/.+\.pak$/i.test(path) || path.toLowerCase() === '/xls/npc/pack_data.pak') {
                const offset = allocation.readUInt32LE(fileId * 8);
                const size = allocation.readUInt32LE(fileId * 8 + 4) - offset;
                const pakHeader = read(offset, 8);
                const tableOffset = pakHeader.readUInt16LE(2);
                const count = pakHeader.readUInt16LE(0);
                const nameTreeOffset = pakHeader.readUInt16LE(6);
                if (count && (tableOffset + count * 8 > size || nameTreeOffset < 8 || nameTreeOffset >= tableOffset)) {
                    archives.push({ path, fileId, offset, size, header: pakHeader.toString('hex'), parseError: '未知归档布局' });
                    fileId++;
                    continue;
                }
                const table = read(offset + tableOffset, count * 8);
                const nameFragments = count ? read(offset + 8, nameTreeOffset - 8).toString('ascii')
                    .split('\0').filter(fragment => /^[ -~]+$/.test(fragment)) : [];
                let memberNames, nameError;
                try { memberNames = readMemberNames(read(offset, tableOffset), count); }
                catch (error) { nameError = error.message; }
                const members = [];
                for (let index = 0; index < count; index++) {
                    const memberSize = table.readUInt32LE(index * 8);
                    const memberOffset = table.readUInt32LE(index * 8 + 4);
                    if (memberOffset + memberSize > size) throw new Error('归档成员越界: ' + path);
                    const header = read(offset + memberOffset, Math.min(memberSize, 12)).toString('hex');
                    const member = { index, name: memberNames?.get(index), offset: memberOffset, size: memberSize, header };
                    if (header.startsWith('fafa5249515301000000')) {
                        try { member.nut = readNut(read(offset + memberOffset, memberSize)); }
                        catch (error) { member.nutError = error.message; }
                    }
                    if (/^\/Script\/sma\//i.test(path)) member.sma = readSma(read(offset + memberOffset, memberSize));
                    if (path.toLowerCase() === '/xls/npc/pack_data.pak') member.npc = readNpcRecords(read(offset + memberOffset, memberSize));
                    members.push(member);
                }
                archives.push({ path, fileId, offset, size, nameFragments, nameError, members });
            }
            fileId++;
        }
    }
    visit(0, '');
    return archives;
}

function findCalls() {
    const calls = [];
    for (const file of readdirSync(arm9Directory).filter(name => /^funcs_\d+\.cs$/.test(name))) {
        let caller;
        let instructions = [];
        const lines = readFileSync(join(arm9Directory, file), 'utf8').split(/\r?\n/);
        for (let line = 0; line < lines.length; line++) {
            const owner = /^        public static void ((?:\w+_)?FUN_[0-9A-F]+)\(/.exec(lines[line]);
            if (owner) {
                caller = owner[1];
                instructions = [];
            }
            const instruction = /^\s*\/\/ ([0-9A-F]{8}): (.+)$/.exec(lines[line]);
            if (!instruction) continue;
            const branch = /^(blx?|b) 0x([0-9a-f]{8})$/i.exec(instruction[2]);
            const target = branch?.[2].toUpperCase();
            if (target && Object.hasOwn(entryPoints, target)) {
                const lr = lines.slice(line + 1, line + 10).join('\n').match(/ctx\.R14 = (0x[0-9A-F]+)u/);
                calls.push({ caller, target: '0x' + target, instruction: branch[1],
                    call: '0x' + instruction[1], lr: branch[1] === 'b' ? undefined : lr?.[1], file, line: line + 1,
                    argumentSetup: instructions.slice(-16) });
            }
            instructions.push(instruction[0].trim());
        }
    }
    return calls.sort((a, b) => a.call.localeCompare(b.call));
}

try {
    const archives = readArchives();
    linkScripts(archives);
    const calls = findCalls();
    const entries = Object.entries(entryPoints).map(([address, description]) => {
        const target = '0x' + address;
        return { address: target, description, directBranches: calls.filter(call => call.target === target).length };
    });
    const scriptBindings = readScriptBindings();
    const index = { scope: 'ARM9 直接分支、原生脚本注册、NPCT 回调和默认 TEXT 引用、NUT 静态调用与 SMA 事件和指令。动态实参、部分动作编号和物理地图归属仍待核实。',
        entries, scriptBindings, archives, calls };
    writeFileSync(outputPath, JSON.stringify(index, null, 2) + '\n');
    console.log('归档 ' + archives.length + '，成员 ' +
        archives.reduce((count, archive) => count + (archive.members?.length ?? 0), 0) +
        '，入口 ' + entries.length + '，直接分支 ' + calls.length);
} finally {
    closeSync(rom);
}
