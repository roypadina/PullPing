import XCTest
@testable import PullPingCore

final class UpdateGroupsTests: XCTestCase {
    func test_everyChoiceIsInExactlyOneGroup() {
        let grouped = UpdateGroup.allCases.flatMap(\.kinds)
        XCTAssertEqual(grouped.count, Set(grouped).count)
        XCTAssertEqual(Set(grouped), Set(UpdateRules.choices))
        XCTAssertEqual(UpdateGroup.shown.count, UpdateGroup.allCases.count - 2, "comments and reviews: not yet")
    }
}
