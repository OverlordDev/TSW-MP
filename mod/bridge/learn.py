"""Writes the file of a train: which of its controls there are and who may move them.

The game describes every control itself, over its local HTTP API. This only reads: nothing in the
game is changed, and neither the mod nor the bridge has to run.

  python learn.py br146                  the train the player sits in
  python learn.py br146 --replace        write the file anew, hand-made changes in it are lost
  python learn.py br146 --cars ID,ID     these vehicles, front to back, instead of the player's train

The groups in the file:
  shared           cab doors, windows, blinds, lights, wipers: anybody beside the train
  driver           throttle, brakes, reverser: only the driver
  passenger_doors  only the driver, and never opened while the train moves
  by_hand          parts that differ from train to train and need code of their own
  off              left alone, with the reason
To change a decision move the line to another group.
"""
import argparse
import json
import re
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT / 'bridge')]
import watch  # noqa: E402

TRAINS = ROOT / 'trains'
FORMAT = 1
# Beside the bridge the game drops one connection in four, and there are a thousand questions to ask.
# One at a time on purpose: the bridge needs its share to tell where the train is.
PATIENCE = 10.0  # s without any answer before giving up
NAME = re.compile(r'[a-z0-9][a-z0-9_-]{0,31}')
VEHICLE = re.compile(r'[0-9A-F]{32}')

DOORS = {'DoorV2Component', 'RailVehicleDoorComponent'}

# What a control is for, in the game's own words (InputIdentifier, the same on every train).
SHARED = {'Headlights', 'HeadlightsBack', 'DitchLights', 'StepLights', 'StepLightsAlt', 'CoachLighting',
          'CabLights', 'CabLightsAlt', 'GaugeLights', 'GaugeLightsAlt', 'Wipers', 'WipersAlt'}
DRIVER = {'Throttle', 'SimpleThrottle', 'Reverser', 'Gear', 'TapChanger', 'AutomaticBrake', 'IndependentBrake',
          'DynamicBrake', 'CruiseControl', 'CruiseControlAdjust'}

SAFETY = 'safety system'
POWER = 'power supply'
BRAKE = 'brake switch'
SOUND = 'horn, bell or sand'
COUPLING = 'coupling'
DOOR_BUTTON = 'door button, the doors themselves are in the file'
UNKNOWN = 'not known'
OFF = (
    (SAFETY, r'Alerter|Emergency|Isolation|PZB|LZB|Sifa|AWS|TPWS|DSD|DRA_|ATP|ATB|KVB|TVM|SpeedSupervision'
             r'|SignallingSystems|WarningDevices|ContactSignaller'),
    (POWER, r'Pantograph|CircuitBreaker|Engine(StartStop|Run)|Battery|FuelPump|GenField|MasterSwitch'),
    (BRAKE, r'[Bb]rake'),
    (SOUND, r'Horn|Bell|Sand'),
    (COUPLING, r'[Cc]ouple'),
    (DOOR_BUTTON, r'GuardsDoors'),
)

# Names, for controls the game gives no purpose. The first match counts.
NAMES = (
    ('off', 'hidden part of a door or handle', r'Proxy'),
    ('off', 'display button', r'^S\d+_|_Button_'),
    ('off', 'destination button', r'Destination'),
    ('off', 'test button', r'Test'),
    ('off', 'moved by the game itself', r'Wiper_?(Blade|Arm|Motor)'),
    ('shared', None, r'Blind|Visor'),
    ('off', DOOR_BUTTON, r'Door'),
    ('off', SAFETY, r'PZB|LZB|Sifa|AWS|TPWS|Emerg|Isolat|Cut-?_?([Oo]ut|Off)|Bridging|Bypass|Contact_?Signal|Alerter'),
    ('off', COUPLING, r'[Cc]oupl|Jumper|Hose'),
    ('off', 'heating or air', r'Heat|HVAC|Climate|AirCon|Demist|Defrost'),
    ('off', POWER, r'Panto|Breaker|MCB|Fuse|Battery|Compressor|Fan|TrainLine'),
    ('off', SOUND, r'Horn|Whistle|Bell|Sand'),
    ('off', 'radio or speakers', r'Speaker|Radio|GSMR|COMM'),
    ('shared', None, r'Window|[Ll]ight|[Ll]amp|HighBeam|Dimmer|Wiper'),
    ('driver', None, r'^([FB]_)?(Throttle|Reverser|MasterController|PowerController|ThrottleAndBrake|AFB(_Speed)?'
                     r'|CruiseControl|DriversBrakeValve|TractionBrakeController'
                     r'|(Train|Auto|Automatic|Independent|Direct|Dynamic|Loco)Brake)(_[FB])?$'),
    ('off', BRAKE, r'[Bb]rak'),
)
# What some authors add to a name: "Uncouple (Push Button)", "FanSwitch (VHID)", "Couple_PushButton".
ADDED = re.compile(r'\s*\((VHID|MultiControl|Handle|(Push|Toggle) ?Button|(Irregular|Simple) ?Leve[rl])\)'
                   r'|_(PushButton|IrregularLever|SimpleLever|VHID)$')
INSIDE = re.compile(r'Cab|Crew|Driver|Guard|Gangway|Corridor|Vestibule|FirstClass|Interior|Toilet|Engine|Locker')
BY_HAND = re.compile(r'Destination|^PIS_')


class Lost(Exception):
    """The game stopped answering, or the train is not there any more: half a file would be worse than none."""


def ask(path):
    """The game's answer, or None if there is no such value. A dropped connection is never a None."""
    until = time.monotonic() + PATIENCE
    while (reply := watch.call('GET', path)).get('Result') not in ('Success', 'Error') and time.monotonic() < until:
        time.sleep(0.05)
    if reply.get('Result') == 'Success':
        return reply
    message = reply.get('Message')
    if reply.get('Result') == 'Error' and message:
        if 'not found' in message:
            raise Lost('the train is not there any more')
        return None
    raise Lost(f'the game does not answer ({reply.get("Result")})')


def value(path):
    values = (ask('get/' + path) or {}).get('Values') or {}
    return next(iter(values.values()), None)


def player_train():
    try:
        count = value('CurrentFormation.FormationLength')
        cars = [value(f'CurrentFormation/{i}.VehicleID') for i in range(int(count or 0))]
    except Lost as why:
        if 'not there' not in str(why):
            raise
        cars = []
    if not cars or not all(isinstance(car, str) and VEHICLE.fullmatch(car) for car in cars):
        raise Lost('sit down in the train first')
    return cars


def read_model(car):
    """Every part of one vehicle: its class and, if it can be operated, what the game says about it."""
    base = 'Timetable/' + car

    def part(name):
        path = f'{base}/{watch.quote(name, safe="")}'
        listed = ask('list/' + path) or {}
        found = {'class': value(path + '.ObjectClass')}
        if not found['class']:
            raise Lost(f'no class for {name}')
        if any(end.get('Name') == 'InputValue' for end in listed.get('Endpoints') or []):
            purpose = value(path + '.Property.InputIdentifier')
            # bInputEnabled says nothing lasting: a reverser is "disabled" while its key is out.
            found.update(purpose=None if purpose == 'None' else purpose,
                         notches=value(path + '.Function.GetNotchCount'))
        return found

    nodes = [node['Name'] for node in (ask('list/' + base) or {}).get('Nodes') or []]
    if not nodes:
        raise Lost('the game lists nothing for this train')
    return {name: part(name) for name in nodes}


def read_train(cars):
    """What the game says, before any decision: classes of the cars in order, and the parts of each class."""
    order, models = [], {}
    for car in cars:
        model = value(f'Timetable/{car}.ObjectClass')
        if not model:
            raise Lost('no class for a car')
        order.append(model)
        if model not in models:
            models[model] = read_model(car)
    return {'cars': order, 'models': models}


def kind(part):
    """How a control is moved. A lever with a single notch always returns to it."""
    if part['class'] in DOORS:
        return 'door'
    if part['notches'] is None:
        return 'button'
    return 'spring' if part['notches'] == 1 else 'lever'


def place(name, part):
    """The group of one control and, for the group "off", why."""
    if part['class'] in DOORS:
        # A door that is not known to be an inner one is treated as the strictest kind.
        return ('shared' if INSIDE.search(name) and 'Passenger' not in name else 'passenger_doors'), None
    if 'Shunt' in name:
        return 'off', 'the same handle again, for shunting'
    purpose = part['purpose']
    if purpose in SHARED:
        return 'shared', None
    if purpose in DRIVER:
        return 'driver', None
    if purpose:
        for why, words in OFF:
            if re.search(words, purpose):
                return 'off', why
    plain = ADDED.sub('', name)
    for group, why, words in NAMES:
        if re.search(words, plain):
            return group, why
    return 'off', UNKNOWN


def sort_out(name, raw):
    """The contents of the train file. Always the same order, whichever PC wrote it."""
    models = {}
    for model, parts in raw['models'].items():
        groups = {'shared': {}, 'driver': {}, 'passenger_doors': {}, 'by_hand': {}, 'off': {}}
        for part_name, part in sorted(parts.items()):
            if 'purpose' in part:
                group, why = place(part_name, part)
                groups[group][part_name] = why or kind(part)
            elif BY_HAND.search(part_name) or BY_HAND.search(part['class']):
                groups['by_hand'][part_name] = part['class']
        models[model] = {group: found for group, found in groups.items() if found}
    return {'format': FORMAT, 'name': name, 'cars': raw['cars'], 'models': dict(sorted(models.items()))}


def differences(old, new):
    """What would change in a file that is already there."""
    lines = []
    if old.get('cars') not in (new['cars'], new['cars'][::-1]):  # read from the other end it is the same train
        lines.append('other cars: ' + ', '.join(old.get('cars') or ['none']))

    def flat(train):
        return {(model, part): (group, what) for model, groups in (train.get('models') or {}).items()
                for group, found in groups.items() for part, what in found.items()}

    before, after = flat(old), flat(new)
    for key in sorted(before.keys() | after.keys()):
        if before.get(key) != after.get(key):
            was, now = ('/'.join(where.get(key) or ('missing',)) for where in (before, after))
            lines.append(f'{key[1]}: {was} in the file, {now} in the game')
    return lines


def report(train, say=print):
    say(f'{train["name"]}: {len(train["cars"])} car(s), {len(train["models"])} kind(s)')
    springs, unknown, by_hand = set(), set(), set()
    for model, groups in train['models'].items():
        say(f'  {model}')
        say('    ' + ', '.join(f'{group.replace("_", " ")} {len(found)}' for group, found in groups.items()))
        springs |= {part for group in ('shared', 'driver') for part, what in groups.get(group, {}).items()
                    if what == 'spring'}
        unknown |= {part for part, why in groups.get('off', {}).items() if why == UNKNOWN}
        by_hand |= set(groups.get('by_hand', {}))
    for text, found in (('Return by themselves, their position does not tell what is switched on', springs),
                        ('Need code of their own', by_hand),
                        ('Not known, left alone', unknown)):
        if found:
            say(f'  {text}: ' + ', '.join(sorted(found)))


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('name', help='short name for the train: small letters, digits, - and _')
    parser.add_argument('--replace', action='store_true')
    parser.add_argument('--cars', type=lambda text: text.upper().split(','))
    args = parser.parse_args(argv)
    if not NAME.fullmatch(args.name):
        return 'A train name has only small letters, digits, - and _, for example br146.'
    if args.cars and not all(VEHICLE.fullmatch(car) for car in args.cars):
        return 'A vehicle id has 32 digits and letters A to F.'
    path = TRAINS / f'{args.name}.json'
    try:
        old = json.loads(path.read_text(encoding='utf-8'))
    except FileNotFoundError:
        old = None
    except ValueError as why:
        if not args.replace:
            return f'{path} cannot be read ({why}). Correct it or add "replace".'
        old = None
    print('Reading the train, up to a minute. Stand still and stay in the level.')
    try:
        train = sort_out(args.name, read_train(args.cars or player_train()))
    except Lost as why:
        return f'Nothing written: {why}.'
    except FileNotFoundError:
        return 'Nothing written: start the game with play.cmd first.'
    report(train)
    if old is not None:
        changes = differences(old, train)
        if not changes:
            print(f'{path} is up to date.')
            return
        print(f'{path} is there already and differs:')
        print('\n'.join('  ' + line for line in changes))
        if not args.replace:
            return 'Nothing written. Add "replace" to write the file anew.'
    path.parent.mkdir(exist_ok=True)
    path.write_text(json.dumps(train, indent=1, ensure_ascii=False) + '\n', encoding='utf-8', newline='\n')
    print(f'Written: {path}')


if __name__ == '__main__':
    sys.exit(main())
