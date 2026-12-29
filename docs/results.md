# Test results

Two PCs, two live games, Rhein-Ruhr Osten, 29 December 2026, game build 27382530. Both PCs recorded the drive, and the recordings were compared afterwards. The gap is the distance along the track between the copy on one PC and the real train on the other.

## BR 146

| Drive | Distance | Top speed | 95% of samples under | Largest gap |
|---|---:|---:|---:|---:|
| First run near the station | 94 m | 20 km/h | 0.14 m | 0.42 m |
| Second run, from the rear cab | 112 m | 22 km/h | 0.26 m | 0.29 m |
| Medium speed | 1.2 km | 65 km/h | 0.82 m | 0.90 m |
| Fast | 3.1 km | 133 km/h | 1.77 m | 2.08 m |
| Way back | 4.3 km | 114 km/h | 1.46 m | **5.72 m** |
| The second PC drives | 140 m | 25 km/h | 0.38 m | 0.58 m |
| Joining a moving train | 1.1 km | 21 km/h | 0.48 m | **5.94 m** |

The 95% column is for the fastest part of each drive. When the train stands, the gap is usually about 1 cm or less. The join itself happened at 18 km/h.

**The two large gaps** came from the watching game freezing, for 0.28 s and for over a second. The copy caught up within about five seconds. The cause of the freezes is not known.

An earlier try of the second drive failed: the copy stayed 4 m ahead the whole way. The cause was fixed and the drive repeated, that is the row above.

Cab controls arrived after about 0.2–0.3 s in the middle case.

## BR 422, four cars

A run between Wuppertal-Unterbarmen and Wuppertal Hbf, with passenger doors, exterior lights, destination boards and cab light mirrored. The gap was not measured. The code for the doors, lights and boards is not in the repository yet.

## One PC, with bots

- Four BR 146 at once, up to 10 km/h, largest error 5 cm.
- A BR 185.5 with ten wagons, 18 km/h.
- A single locomotive up to 140 km/h.

## Not tested

- More than two live players.
- Joining a train at higher speed.
- Two trains on the same track, or riding in a friend's train.
- Routes other than Osten and the Training Centre.
