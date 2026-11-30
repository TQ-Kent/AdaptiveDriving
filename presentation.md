Part 4: Testing

"In this part, I'll explain how we test the AI, and what the tests show.

We test on three levels.

Second, the tactics tests. The AI's decision-maker, the part that decides when to attack, defend or back off, is tested on its own, outside the game. We give it 16 short duel situations and check its answer. For example:

a faster car approaching a hairpin should attack;
if there's no room, it must not attack;
if a late move down the inside has no safe way to abort, it must be rejected;
in the middle of a corner, or in the crowded first part of lap 1, it must not start a new move.
All 16 cases pass.

Third, and most important, full races. Every race writes two logs. One records events like overtakes, crashes and penalties. The other records every car's speed, steering, throttle and brake four times per second. After each race we read these logs to find out not just what went wrong, but why.

We tested different scenarios:

a human player with a few AI cars;
a human with a full grid of 22 AI cars;
AI-only races with collisions on;
ghost mode, where cars can't touch.
We also automated the testing. A script starts Unity, runs a 22-car race, waits for the result, and stops, with no one at the keyboard. That let us run controlled experiments.

For example, we compared the current version against two possible improvements. Each version got three races, and each race started from exactly the same saved learning data, so the comparison was fair.

The first improvement was about driver skill. Each AI driver has a skill level, so the better drivers should be faster. But during a race, every AI car learns the fastest speed at which it can take each corner without going off. All the cars are identical, so they all learn the same limit, and in those corners the weaker drivers end up just as fast as the best ones. The idea was: once a corner's limit has been learned, weaker drivers take it a few percent below that limit, while the best driver stays at it. We expected a clearer gap between strong and weak drivers, and so more overtaking.

The second improvement was about safety on the first lap. Most crashes happen at the first chicane on lap 1, where 22 cars arrive close together and brake at the same time. The cars at the back run into cars that have slowed down ahead of them. The idea was: during the first part of lap 1, every AI car keeps a bigger gap to the car in front, half a second instead of a third. That should spread the pack out before the chicane and give each car more room to brake.

The result was honest and useful. Neither improvement beat the current version. With the first one, the better drivers were still not clearly faster, and there were more crashes. With the second one, the crashes still happened at the same chicane, about as often as before. So we reverted both. We also learned something important about our testing: with the same code, the number of crashes ranged from 3 to 14 between races. So one race is not enough to prove a change works. We need several races per change.

In total, we have analysed about 40 logged races. Every fix you'll see in the next part came from a cause we found in these logs."