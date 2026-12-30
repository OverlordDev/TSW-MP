"""Files of trains are changed by hand: a mistake must be named, never sent to the game."""
import contextlib
import copy
import io
import json
import re
import tempfile
import unittest
from pathlib import Path

import paths
import learn
import train_file

CAB_FIELDS = paths.cab_fields()

TRAIN = {'format': 1, 'name': 'two', 'cars': ['Loco_C', 'Coach_C', 'Coach_C'], 'models': {
    'Loco_C': {'driver': {'Throttle (Irregular Lever)': 'lever', 'Horn': 'button'}, 'shared': {'CabLight': 'spring'},
               'by_hand': {'Board': 'Board_C'}, 'off': {'Fuse': 'power supply'}},
    'Coach_C': {'passenger_doors': {'Door_R': 'door', 'Door_L': 'door'}}}}


class Files(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)

    def load(self, train, name='two'):
        text = train if isinstance(train, str) else json.dumps(train)
        (self.folder / f'{name}.json').write_text(text, encoding='utf-8')
        return train_file.load(name, self.folder)

    def test_the_files_in_the_project(self):
        plans = {path.stem: train_file.load(path.stem) for path in learn.TRAINS.glob('*.json')}
        self.assertLessEqual({'br146', 'br422'}, set(plans))
        for name, plan in plans.items():
            shown = io.StringIO()
            with contextlib.redirect_stdout(shown):
                self.assertFalse(train_file.main([name]))
            self.assertIn(f'ok    {name}.json', shown.getvalue())
        parts = {part for section in plans['br146'].sections.values() for _, _, part in section}
        self.assertLessEqual(set(CAB_FIELDS), parts)
        # Asked for by the user on 2026-12-30, although the code written for these trains left them out.
        self.assertLessEqual({(1, 'lever', 'AFB_F'), (1, 'lever', 'AFB_B')}, set(plans['br146'].sections['driver']))
        for car in 1, 4:
            self.assertIn((car, 'door', 'FirstClassDoor'), plans['br422'].sections['shared'])
            for handle in 'MasterController', 'Reverser':
                self.assertIn((car, 'lever', handle), plans['br422'].sections['driver'])

    def test_the_list_for_the_mod(self):
        plan = self.load(TRAIN)
        text = plan.write(self.folder).read_text(encoding='utf-8')
        self.assertEqual(text, f'train\ttwo\t{plan.hash}\n'
                               'car\tLoco_C\ncar\tCoach_C\ncar\tCoach_C\n'
                               'shared\t1\tspring\tCabLight\n'
                               'driver\t1\tbutton\tHorn\ndriver\t1\tlever\tThrottle (Irregular Lever)\n'
                               'passenger_doors\t2\tdoor\tDoor_L\npassenger_doors\t2\tdoor\tDoor_R\n'
                               'passenger_doors\t3\tdoor\tDoor_L\npassenger_doors\t3\tdoor\tDoor_R\n')
        self.assertEqual(sorted(path.name for path in self.folder.iterdir()), ['train-two.txt', 'two.json'])

    def test_the_hash_tells_two_files_apart(self):
        plan = self.load(TRAIN)
        other = copy.deepcopy(TRAIN)
        other['models']['Loco_C'] = dict(reversed(other['models']['Loco_C'].items()))
        other['models']['Loco_C']['off'] = {'Fuse': 'another reason'}
        self.assertEqual(self.load(other).hash, plan.hash)  # nothing that is sent has changed
        other['models']['Loco_C']['shared']['Horn'] = other['models']['Loco_C']['driver'].pop('Horn')
        self.assertNotEqual(self.load(other).hash, plan.hash)
        other = copy.deepcopy(TRAIN)
        other['cars'].append('Coach_C')
        self.assertNotEqual(self.load(other).hash, plan.hash)

    def test_names_the_game_really_uses(self):
        for car in 'RVM_WPH_MRCE_BR185-5_C', 'RVM_WPH_Shimmns-TTU_722_C', 'RVM_TTC_SD40-2_C':
            plan = self.load({**TRAIN, 'cars': [car], 'models': {car: {'shared': {'el/pn_F': 'lever', 'Light (VHID)': 'lever'}}}})
            self.assertEqual(plan.cars, (car,))

    def test_mistakes(self):
        def changed(**what):
            return {**copy.deepcopy(TRAIN), **what}

        def loco(**groups):
            train = copy.deepcopy(TRAIN)
            train['models']['Loco_C'].update(groups)
            return train

        for train, why in (
                ('{', 'two.json'), ('[]', 'format'), (changed(format=2), 'format'), (changed(name='one'), 'name'),
                (changed(cars=[]), 'cars'), (changed(cars=['Loco_C']), 'do not match'),
                (changed(cars=['Loco_C', 'Coach_C', 'A\tB']), 'no list of cars'), (changed(cars=['']), 'no list of cars'), (changed(models={}), 'do not match'),
                (loco(drivers={}), 'no such group: drivers'), (loco(driver=['Horn']), 'not a list of controls'),
                (loco(driver={'CabLight': 'lever'}), 'CabLight is both in'), (loco(driver={'A': 'handle'}), "'handle'"),
                (loco(driver={'A': None}), 'None'), (loco(driver={'A\nB': 'lever'}), 'bad name'),
                (loco(off={'Throttle (Irregular Lever)': 'x'}), 'is both in'),
                (loco(passenger_doors={'Wiper': 'lever'}), 'not a door'),
                (json.dumps(TRAIN).replace('"Horn": "button"', '"Horn": "button", "Horn": "lever"'), 'Horn is there twice')):
            with self.subTest(why):
                with self.assertRaisesRegex(ValueError, r'^two\.json: .*' + re.escape(why)
                                            if why != 'two.json' else r'^two\.json: '):
                    self.load(train)
        for name in '../two', 'Two', '':
            with self.assertRaisesRegex(ValueError, 'not a train name'):
                train_file.load(name, self.folder)
        with self.assertRaisesRegex(ValueError, 'nothere.json'):
            train_file.load('nothere', self.folder)


if __name__ == '__main__':
    unittest.main()
