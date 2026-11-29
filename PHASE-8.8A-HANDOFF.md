# Phase 8.8a Navigation and Recovery Handoff

**Implementation Complete — Manual Acceptance Passed — Known Limitations / Test Exceptions Documented**

Manual acceptance in the Unity Editor confirmed improved wall routing and successful recovery from some local entanglements. Units can still become entangled in open space. The cause of that behavior has yet to be investigated.

## Final verification

- Gameplay PlayMode passed **298 of 300** tests. Both failures reproduce historical forced-arrival assertions in `FormationArrivesAndRecordsRequestCosts`. The 10-unit case reached **7/10** and the 100-unit case reached **56/100**. The original assertions remain in place.
- Phase 7 Direct Movement passed **4/4**. The Unit 21, Unit 3, and Unit 62 Following recovery replays passed.
- Both real long-wall variants reached **16/16** with FinalApproachHandoff disabled. The three fixed FinalApproachHandoff positive cases passed with targeted enablement, including movement, handoff at the same cursor, and arrival at the original slot.

## Known limitations

- Formation assignment can still contribute to crowd congestion. Dense occupancy can form closed regions without a continuous safe path through the current unit positions. A bounded local A* failure alone does not establish that a route is physically impossible.
- Following can repeat searches at the same obstruction and return `NoReattach` repeatedly.
- FinalApproachHandoff is off by default and is limited to targeted enablement. In the 100-unit stress comparison, its **72 search dispatches produced zero handoffs**. Following P95 queue delay increased by **250 ms** and **300 ms** in two of three paired runs.
- Async job completion and consumption timing can vary between runs with identical inputs.
- Unity reported a Persistent Allocation warning on exit. A similar warning appeared in the historical R4 run. The allocation owner remains unconfirmed.
