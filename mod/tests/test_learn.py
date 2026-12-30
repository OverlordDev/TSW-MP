"""The file of a train: what the game says about BR 146 and BR 422 must end up in the right groups."""
import contextlib
import io
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock
from urllib.parse import unquote

import paths
import learn

CAB_FIELDS = paths.cab_fields()

SAID = json.loads((Path(__file__).parent / 'data' / 'trains.json').read_text(encoding='utf-8'))
BR146 = 'RVM_TTC_BR146_C'
# The parts of a BR 422 that were found by hand, one after another, before this program existed.
BR422_CAB = {'Blind', 'CabDoorBlind', 'CabWindowBlind', 'CabLight', 'CabSpotLight', 'CabSpotLightDimmer',
             'GaugeLightsDimmer', 'PassengerLights', 'Window_L', 'Window_R', 'Wiper', 'Headlights',
             'CabDoor', 'CabDoor_L', 'CabDoor_R'}
BR422_DOORS = {f'PassengerDoor_{end}{side}' for end in 'FMB' for side in 'LR'}


def said(name):
    """What read_train() returned for this train in the game on 2026-12-30."""
    models = {}
    for model, parts in SAID[name]['models'].items():
        models[model] = {}
        for text in parts:
            part, kind, *rest = text.split('|')
            models[model][part] = {'class': kind}
            if rest:
                purpose, notches = (None if x == '-' else x for x in rest)
                models[model][part].update(purpose=purpose, notches=notches and int(notches))
    return {'cars': SAID[name]['cars'], 'models': models}


class Game:
    """Answers like the local HTTP API of the game."""

    def __init__(self, raw, seated=True):
        self.cars = {f'{i:032X}': model for i, model in enumerate(raw['cars'], 1)}
        self.models, self.seated, self.asked = raw['models'], seated, 0
        self.drop_at = self.gone_at = self.drop_each = None

    def call(self, method, path):
        assert method == 'GET', 'learning must not change anything'
        self.asked += 1
        if self.drop_at and self.asked >= self.drop_at:
            return {'Result': 'timed out'}
        if self.drop_each and self.asked % self.drop_each == 0:
            return {'Result': '[WinError 10053]'}
        if self.gone_at and self.asked >= self.gone_at:
            return {'Result': 'Error', 'Message': f'Node {path} not found'}
        good = lambda **values: {'Result': 'Success', 'Values': values}
        none = {'Result': 'Error', 'Message': 'Node failed to return valid data.'}
        verb, _, path = path.partition('/')
        if path.startswith('CurrentFormation'):
            if not self.seated:
                return {'Result': 'Error', 'Message': f'Node {path} not found'}
            if path.endswith('FormationLength'):
                return good(FormationLength=len(self.cars))
            return good(VehicleID=list(self.cars)[int(path.split('/')[1].split('.')[0])])
        _, car, *part = path.split('/')
        if verb == 'list' and not part:
            return {'Result': 'Success', 'Nodes': [{'Name': name} for name in self.models[self.cars[car]]]}
        if not part:
            car, _, end = car.partition('.')
            return good(ObjectClass=self.cars[car])
        assert len(part) == 1, 'a name with a slash must be quoted'
        if verb == 'list':
            about = self.models[self.cars[car]][unquote(part[0])]
            ends = ['ObjectClass'] + ['InputValue'] * ('purpose' in about)
            return {'Result': 'Success', 'Endpoints': [{'Name': end} for end in ends]}
        name, _, end = part[0].partition('.')
        about = self.models[self.cars[car]][unquote(name)]
        if end == 'ObjectClass':
            return good(ObjectClass=about['class'])
        if end == 'Property.InputIdentifier':
            return good(identifier=about['purpose'] or 'None')
        if end == 'Function.GetNotchCount':
            return none if about['notches'] is None else good(ReturnValue=about['notches'])
        raise AssertionError(path)


class Groups(unittest.TestCase):
    def test_br146_has_every_control_of_the_hand_made_profile(self):
        groups = learn.sort_out('br146', said('br146'))['models'][BR146]
        self.assertEqual(set(groups['shared']), set(CAB_FIELDS[:paths.CAB_LOOSE]))
        self.assertEqual(set(groups['driver']) - {'AFB_F', 'AFB_B'}, set(CAB_FIELDS[paths.CAB_LOOSE:]))
        self.assertEqual({part for part, what in groups['shared'].items() if what == 'door'},
                         set(CAB_FIELDS[:paths.CAB_DOORS]))
        self.assertEqual({part for part, what in groups['shared'].items() if what == 'spring'},
                         {'PassengerLights_F', 'PassengerLights_B'})

    def test_br422_has_everything_found_by_hand(self):
        train = learn.sort_out('br422', said('br422'))
        cars = [train['models'][model] for model in train['cars']]
        self.assertEqual(len(cars), 4)
        for car in cars:
            self.assertEqual(set(car['passenger_doors']), BR422_DOORS)
            self.assertEqual(set(car['by_hand']), {'DestinationDisplay'})
        for car in cars[0], cars[3]:
            self.assertEqual(set(car['shared']) - {'FirstClassDoor'}, BR422_CAB)
            self.assertEqual(set(car['driver']), {'MasterController', 'Reverser'})
            self.assertEqual({part for part, what in car['shared'].items() if what == 'spring'},
                             {'CabLight', 'PassengerLights'})
        for car in cars[1], cars[2]:
            self.assertEqual(set(car), {'passenger_doors', 'by_hand'})

    def test_every_control_is_in_one_group(self):
        for name in SAID:
            raw = said(name)
            train = learn.sort_out(name, raw)
            for model, parts in raw['models'].items():
                placed = [part for group, found in train['models'][model].items() if group != 'by_hand'
                          for part in found]
                self.assertEqual(sorted(placed), sorted(part for part, about in parts.items() if 'purpose' in about))

    def test_names_that_look_alike(self):
        for name, purpose, group in (
                ('WindowHeating', None, 'off'), ('LeftCabDoorProxy_Interior', None, 'off'),
                ('WiperBlade_F', None, 'off'), ('PassengerDoors_FR', None, 'off'), ('CabDoorBlind', None, 'shared'),
                ('ShuntingControl_FL', 'Throttle', 'off'), ('Fuse_Headlights', None, 'off'),
                ('CabLight_MCB', None, 'off'), ('DCP_LampTest', None, 'off'), ('Throttle (FuseControl)', None, 'off'),
                ('Throttle (Irregular Lever)', None, 'driver'), ('MasterController', 'Throttle', 'driver'),
                ('HandBrake', None, 'off'), ('EmergencyBrake', 'EmergencyBrake', 'off'),
                ('Headlight_F', None, 'shared'), ('Something', 'NewInTheGame', 'off'), ('Something', None, 'off')):
            part = {'class': 'PushButtonComponent', 'purpose': purpose, 'notches': None}
            self.assertEqual(learn.place(name, part)[0], group, name)

    def test_an_unclear_door_gets_the_strictest_rule(self):
        for name, group in (('CabDoor_FL', 'shared'), ('GangwayDoor', 'shared'), ('PassengerDoor_FL', 'passenger_doors'),
                            ('PassengerDoorInterior', 'passenger_doors'), ('Door_FL', 'passenger_doors')):
            part = {'class': 'DoorV2Component', 'purpose': None, 'notches': None}
            self.assertEqual(learn.place(name, part)[0], group, name)


class Program(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.trains = Path(folder.name) / 'trains'

    def run_it(self, game, *args):
        out = io.StringIO()
        with (mock.patch.object(learn, 'TRAINS', self.trains), mock.patch.object(learn.watch, 'call', game.call),
              mock.patch.object(learn, 'PATIENCE', 0.0 if game.drop_at else 5.0), mock.patch.object(learn.time, 'sleep'),
              contextlib.redirect_stdout(out)):
            return learn.main(list(args)), out.getvalue()

    def test_reads_the_train_of_the_player(self):
        for name in SAID:
            with self.subTest(name):
                error, text = self.run_it(Game(said(name)), name)
                self.assertIsNone(error, text)
                written = json.loads((self.trains / f'{name}.json').read_text(encoding='utf-8'))
                self.assertEqual(written, learn.sort_out(name, said(name)))

    def test_a_dropped_link_or_a_reloaded_level_writes_nothing(self):
        for what in 'drop_at', 'gone_at':
            for when in 1, 3, 40, 300:
                with self.subTest(what, when=when):
                    game = Game(said('br146'))
                    setattr(game, what, when)
                    error, _ = self.run_it(game, 'br146')
                    self.assertIn('Nothing written', error)
                    self.assertFalse(self.trains.exists())

    def test_a_game_that_drops_every_fourth_question(self):
        game = Game(said('br146'))
        game.drop_each = 4
        error, _ = self.run_it(game, 'br146')
        self.assertIsNone(error)
        self.assertEqual(json.loads((self.trains / 'br146.json').read_text(encoding='utf-8')),
                         learn.sort_out('br146', said('br146')))

    def test_on_foot(self):
        error, _ = self.run_it(Game(said('br146'), seated=False), 'br146')
        self.assertIn('sit down', error)

    def test_a_changed_file_is_kept(self):
        self.run_it(Game(said('br146')), 'br146')
        path = self.trains / 'br146.json'
        train = json.loads(path.read_text(encoding='utf-8'))
        groups = train['models'][BR146]
        groups['off']['Blind_FL'] = groups['shared'].pop('Blind_FL')
        path.write_text(json.dumps(train), encoding='utf-8')
        mine = path.read_bytes()
        error, text = self.run_it(Game(said('br146')), 'br146')
        self.assertIn('Nothing written', error)
        self.assertIn('Blind_FL: off/lever in the file, shared/lever in the game', text)
        self.assertEqual(path.read_bytes(), mine)
        error, _ = self.run_it(Game(said('br146')), 'br146', '--replace')
        self.assertIsNone(error)
        self.assertEqual(json.loads(path.read_text(encoding='utf-8')), learn.sort_out('br146', said('br146')))

    def test_the_other_end_is_the_same_train(self):
        self.run_it(Game(said('br422')), 'br422')
        raw = said('br422')
        raw['cars'].reverse()
        error, text = self.run_it(Game(raw), 'br422')
        self.assertIsNone(error)
        self.assertIn('up to date', text)

    def test_bad_names(self):
        for name in '../server', 'BR 146', '':
            error, _ = self.run_it(Game(said('br146')), name)
            self.assertIn('small letters', error)
        self.assertFalse(self.trains.exists())


class Files(unittest.TestCase):
    def test_the_files_in_the_project(self):
        """They may be changed by hand, but every control must still be in one group and no other."""
        for path in sorted((paths.MOD / 'trains').glob('*.json')):
            with self.subTest(path.name):
                train = json.loads(path.read_text(encoding='utf-8'))
                self.assertEqual((train['format'], train['name']), (learn.FORMAT, path.stem))
                self.assertEqual(set(train['cars']), set(train['models']))
                for groups in train['models'].values():
                    placed = [part for found in groups.values() for part in found]
                    self.assertEqual(len(placed), len(set(placed)))


if __name__ == '__main__':
    unittest.main()
