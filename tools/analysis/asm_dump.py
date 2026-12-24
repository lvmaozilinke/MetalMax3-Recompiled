# 用法: python tools/analysis/asm_dump.py asm|callers|callees|rebuild <地址>... (读取 build/recompiled/ARM9 生成代码里的汇编注释, 注意热点函数的 callers 输出很长)
import re, sys, glob, os, pickle
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
D = os.path.join(ROOT, 'build', 'recompiled', 'ARM9')
IDX = os.path.join(ROOT, 'build', 'func_index.pkl')

def build():
    funcs = {}   # name -> (file, start, end)
    callers = {}  # callee -> set(caller)
    for f in sorted(glob.glob(os.path.join(D, 'funcs_*.cs'))):
        lines = open(f, encoding='utf-8', errors='replace').read().split('\n')
        cur = None; start = 0
        for i, l in enumerate(lines):
            m = re.match(r'\s+public static void (FUN_\w+|EXT_FUN_\w+|OV\d+_FUN_\w+)\(RecompContext ctx\)\s*$', l)
            if m:
                if cur: funcs[cur] = (f, start, i)
                cur = m.group(1); start = i
                continue
            if cur:
                m2 = re.search(r'Funcs\.(\w+)\(ctx\)', l)
                if m2: callers.setdefault(m2.group(1), set()).add(cur)
        if cur: funcs[cur] = (f, start, len(lines))
    pickle.dump((funcs, callers), open(IDX, 'wb'))

def load():
    if not os.path.exists(IDX): build()
    return pickle.load(open(IDX, 'rb'))

def asm(name, funcs):
    f, s, e = funcs[name]
    lines = open(f, encoding='utf-8', errors='replace').read().split('\n')[s:e]
    out = []
    for l in lines:
        t = l.strip()
        if re.match(r'// [0-9A-F]{8}: ', t) or t.startswith('L_'):
            out.append(t)
        elif 'Funcs.' in t and '(ctx)' in t:
            out.append('    -> ' + t)
        elif re.search(r'ctx\.R\d+ = 0x[0-9A-F]+u;', t) and 'Cycles' not in t:
            pass
    return '\n'.join(out)

if __name__ == '__main__':
    funcs, callers = load()
    cmd = sys.argv[1]
    if cmd == 'rebuild': build(); print('ok')
    elif cmd == 'asm':
        for n in sys.argv[2:]:
            n = 'FUN_' + n.upper().replace('FUN_','') if not n.startswith(('EXT','OV')) else n
            n = n.replace('FUN_0X','FUN_')
            print('=== ' + n); print(asm(n, funcs) if n in funcs else 'NOT FOUND')
    elif cmd == 'callers':
        for n in sys.argv[2:]:
            n = 'FUN_' + n.upper()
            print(n, '<-', sorted(callers.get(n, [])))
    elif cmd == 'callees':
        for n in sys.argv[2:]:
            n = 'FUN_' + n.upper()
            f, s, e = funcs[n]
            body = '\n'.join(open(f, encoding='utf-8', errors='replace').read().split('\n')[s:e])
            print(n, '->', sorted(set(re.findall(r'Funcs\.(\w+)\(ctx\)', body)) - {n}))

