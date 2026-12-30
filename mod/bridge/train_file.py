"""Checks the file of a train (mod/trains) and turns it into the plain list the mod reads.

  python train_file.py          check every file
  python train_file.py br146    only this one

Files are changed by hand, so everything the mod relies on is checked here, and only here. The mod gets
run/train-NAME.txt: every control on a line of its own, in the order in which their values travel. The
hash of that list goes with every command, so two different files are never mixed up.
"""
import hashlib
import json
import os
import re
import sys
from pathlib import Path

import learn

SECTIONS = ('shared', 'driver', 'passenger_doors')
KINDS = ('door', 'lever', 'button', 'spring')


def need(fact, why):
    if not fact:
        raise ValueError(why)


def no_twins(pairs):
    """JSON takes the last of two equal names without a word; moving lines by hand makes such pairs."""
    names = [name for name, _ in pairs]
    for name in names:
        need(names.count(name) == 1, f'{name} is there twice')
    return dict(pairs)


class Plan:
    """The controls of a train, in one order for everybody: by section, by car, by name."""

    def __init__(self, train, name):
        need(isinstance(train, dict) and train.get('format') == learn.FORMAT, f'not a train file of format {learn.FORMAT}')
        need(learn.NAME.fullmatch(name) and train.get('name') == name, 'the name inside is not the name of the file')
        cars, models = train.get('cars'), train.get('models')
        need(isinstance(cars, list) and cars and all(isinstance(car, str) and re.fullmatch(r'\S+', car) for car in cars),
             'no list of cars')
        need(isinstance(models, dict) and set(models) == set(cars), 'cars and models do not match')
        for model, groups in models.items():
            self.check(model, groups)
        self.name, self.cars = name, tuple(cars)
        self.sections = {section: tuple((i, what, part) for i, car in enumerate(cars, 1)
                                        for part, what in sorted(models[car].get(section, {}).items()))
                         for section in SECTIONS}
        lines = [f'car\t{car}' for car in self.cars]
        lines += [f'{section}\t{car}\t{what}\t{part}' for section in SECTIONS
                  for car, what, part in self.sections[section]]
        self.body = ''.join(line + '\n' for line in lines)
        self.hash = hashlib.sha256(self.body.encode()).hexdigest()[:8]

    @staticmethod
    def check(model, groups):
        need(isinstance(groups, dict), f'{model}: no groups')
        seen = {}
        for group, found in groups.items():
            need(group in SECTIONS + ('by_hand', 'off'), f'{model}: no such group: {group}')
            need(isinstance(found, dict), f'{model}: {group} is not a list of controls')
            for part, what in found.items():
                need(part and part.isprintable() and part == part.strip(), f'{model}: bad name in {group}: {part!r}')
                need(part not in seen, f'{model}: {part} is both in {seen.get(part)} and in {group}')
                seen[part] = group
                if group in SECTIONS:
                    need(what in KINDS, f'{model}: {part} in {group} must be one of {", ".join(KINDS)}, not {what!r}')
                if group == 'passenger_doors':
                    need(what == 'door', f'{model}: {part} in passenger_doors is not a door')

    def write(self, run):
        """For the mod. It may be reading at this very moment, so the file appears in one piece."""
        path = Path(run) / f'train-{self.name}.txt'
        fresh = path.with_suffix('.new')
        fresh.write_text(f'train\t{self.name}\t{self.hash}\n{self.body}', encoding='utf-8', newline='\n')
        os.replace(fresh, path)
        return path


def load(name, folder=None):
    need(learn.NAME.fullmatch(name), f'{name!r} is not a train name')
    path = Path(folder or learn.TRAINS) / f'{name}.json'
    try:
        return Plan(json.loads(path.read_text(encoding='utf-8-sig'), object_pairs_hook=no_twins), name)
    except (OSError, ValueError) as error:
        raise ValueError(f'{path.name}: {error}') from None


def main(argv=None):
    names = (sys.argv[1:] if argv is None else argv) or sorted(path.stem for path in learn.TRAINS.glob('*.json'))
    wrong = 0
    for name in names:
        try:
            plan = load(name)
        except ValueError as error:
            wrong += 1
            print(f'WRONG {error}')
        else:
            print(f'ok    {name}.json: {len(plan.cars)} car(s), '
                  + ', '.join(f'{section} {len(found)}' for section, found in plan.sections.items()))
    return wrong and 1


if __name__ == '__main__':
    sys.exit(main())
