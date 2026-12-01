import copy
import unittest

import static_addresses as cache


class StaticAddressCacheTests(unittest.TestCase):
    def setUp(self):
        owner = cache.OWNER
        self.name = cache.PREFIX+'state'
        helper = '__DotCcInitializeGlobals_0'
        self.install = ('state_type*', self.name)
        self.source = (self.name,'state_type*','Globals','state')
        def ref(at, op, typ, field):
            return dict(offset=at, opcode=op, target_type=typ, target_field=field)
        self.document = {
            'fields': [dict(type=owner,name='Globals',attributes=16,signature='061101'),
                       dict(type=owner+'+CPythonGlobals',name='state',attributes=0,signature='061102'),
                       dict(type=owner,name=self.name,attributes=16,signature='060F1102')],
            'methods': [dict(type=owner,name='.cctor',field_sites=[],call_sites=[
                        dict(offset=0,target_type=owner,target_method=helper)]),
                        dict(type=owner,name=helper,field_sites=[
                            ref(0,'ldsflda',owner,'Globals'),ref(5,'ldflda',owner+'+CPythonGlobals','state'),
                            ref(15,'stsfld',owner,self.name)],call_sites=[
                            dict(offset=10,target_type='System.Runtime.CompilerServices.Unsafe',target_method='AsPointer')]),
                        dict(type=owner,name='use',field_sites=[ref(0,'ldsfld',owner,self.name)],call_sites=[])],
            'calls':[dict(caller_type=owner,caller_method='.cctor',target_type=owner,target_method=helper)]}

    def check(self, document):
        def require(value, message):
            if not value:
                raise ValueError(message)
        return cache.inspect(require, document, [self.install], [self.source])

    def test_static_value_storage(self):
        self.assertEqual({'fields':1,'stores':1,'loads':1}, self.check(self.document))

    def test_rejects_rebinding_escape_and_wrong_storage(self):
        for name, changes in (
                ('mutable-pointer-address', {'opcode':'ldsflda'}),
                ('late-store', {'opcode':'stsfld'}),
                ('wrong-owner', {'target_type':'Other'})):
            with self.subTest(name):
                document = copy.deepcopy(self.document)
                document['methods'][2]['field_sites'][0].update(changes)
                with self.assertRaises(ValueError):
                    self.check(document)
        self.document['methods'][1]['field_sites'][1]['target_field'] = 'another'
        with self.assertRaisesRegex(ValueError, 'declared static value-type field'):
            self.check(self.document)
