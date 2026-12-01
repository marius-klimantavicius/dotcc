"""Prove the generated static pointer cache against the selected assembly and sources."""
import re
from collections import Counter

OWNER = 'Managed.Interpreters.CPython'
PREFIX = '__dotcc_globalAddress_'
DECL = re.compile(r'^\s*internal static unsafe (\w+\*+) (__dotcc_globalAddress_\w+);$', re.M)
INSTALL = re.compile(r'^\s*(__dotcc_globalAddress_\w+) = \((\w+\*+)\)global::System\.Runtime\.CompilerServices\.Unsafe\.AsPointer\(ref global::Managed\.Interpreters\.CPython\.(Globals|CPythonGlobalsSpecial)\.(\w+)\);$', re.M)


def inspect(require, document, declarations, installs):
    fields = {(f['type'], f['name']): f for f in document.get('fields', [])}
    names = {name for owner, name in fields if name.startswith(PREFIX)}
    if not (names or declarations or installs):
        return None
    declared = {name: typ for typ, name in declarations}
    installed = {name: (typ, storage, root) for name, typ, storage, root in installs}
    require(len(declarations) == len(installs) == len(names) and names == declared.keys() == installed.keys(),
            'D10 static pointer declaration/installation closure differs')
    methods = {(m['type'], m['name']): m for m in document['methods']}
    initializer = methods[OWNER, '.cctor']
    helpers = Counter(c['target_method'] for c in document['calls'] if c['target_type'] == OWNER)
    runs = Counter(c['target_method'] for c in initializer['call_sites'] if c['target_type'] == OWNER)
    locations = Counter((s['target_type'], s['target_field'], s['opcode'])
                        for m in document['methods'] for s in m.get('field_sites', []))
    reads, writes = Counter(), Counter()
    for method in document['methods']:
        sites = method.get('field_sites', [])
        if not any(s['target_field'] in names for s in sites):
            continue
        calls = {s['offset']: s for s in method['call_sites']}
        refs = {s['offset']: s for s in sites}
        for site in sites:
            name = site['target_field']
            if name not in names:
                continue
            typ, storage, root = installed[name]
            field = fields[OWNER, name]
            require(site['target_type'] == OWNER and field['attributes'] & 16 and field['signature'].startswith('060F')
                    and typ == declared[name] and root == name[len(PREFIX):], 'D10 static cache owner/type differs')
            if site['opcode'] == 'ldsfld':
                reads[name] += 1
                continue
            writes[name] += 1
            helper = method['name']
            require(site['opcode'] == 'stsfld' and method['type'] == OWNER and helper.startswith('__DotCcInitializeGlobals_')
                    and runs[helper] == 1 and helpers[helper] == 1,
                    'D10 mutable or multiply invoked static cache installation')
            at = site['offset']
            to_pointer = calls.get(at-5, {})
            require((to_pointer.get('target_type'), to_pointer.get('target_method')) ==
                    ('System.Runtime.CompilerServices.Unsafe', 'AsPointer'), 'D10 unexpected cache address conversion')
            if storage == 'Globals':
                a, b = refs.get(at-15, {}), refs.get(at-10, {})
                require((a.get('opcode'), a.get('target_type'), a.get('target_field')) == ('ldsflda', OWNER, 'Globals')
                        and (b.get('opcode'), b.get('target_type'), b.get('target_field')) == ('ldflda', OWNER+'+CPythonGlobals', root)
                        and fields[OWNER, 'Globals']['signature'].startswith('0611')
                        and fields[OWNER+'+CPythonGlobals', root]['signature'][2:] == field['signature'][4:],
                        'D10 cache does not address the declared static value-type field')
            else:
                owner = OWNER+'+CPythonGlobalsSpecial'
                getter = methods[owner, 'get_'+root]
                alloc = methods[owner, '.cctor']
                backing = '__dotcc_flexible_'+root
                call = calls.get(at-10, {})
                require((call.get('target_type'), call.get('target_method')) == (owner, getter['name'])
                        and getter['signature'] == '000010'+field['signature'][4:] and getter['il_bytes'] == 6
                        and getter['field_sites'] == [dict(offset=0, opcode='ldsfld', target_type=owner, target_field=backing)]
                        and fields[owner, backing]['signature'] == field['signature'] and fields[owner, backing]['attributes'] & 16
                        and locations[owner, backing, 'stsfld'] == 1
                        and locations[owner, backing, 'ldsflda'] == 0
                        and any(s['target_type'] == OWNER+'+Libc' and s['target_method'] == 'GlobalAlignedZeroed'
                                and any(f['offset'] == s['offset']+5 and f['opcode'] == 'stsfld' and f['target_field'] == backing
                                        for f in alloc['field_sites']) for s in alloc['call_sites']),
                        'D10 special static address has no single pinned allocation')
    require(set(writes) == set(reads) == names and all(n == 1 for n in writes.values()),
            'D10 missing, unused or multiply assigned static pointer')
    return {'fields':len(names), 'loads':sum(reads.values()), 'stores':sum(writes.values())}
