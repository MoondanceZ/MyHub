"""Charging dock with a floating M2 retainer. All lengths in mm."""
import math
from pathlib import Path

import cadquery as cq
import trimesh

SIZE, DEPTH, RADIUS = 46.0, 22.5, 5.8
SIDE_GAP, FRONT_GAP = 0.65, 1.0
LIP_HEIGHT = 1.5  # measured up the screen from the case's lower edge
TILT, REAR_HEIGHT, FOOT = 20, 26, 4.5
PORT = 8.6  # nominal distance from glass to USB centre, per Waveshare drawing
# R-CHOSS PD140W vertical elbow, Tmall SKU 5392518934751. The 7 mm body
# thickness excludes the unmeasured shoulder. The metal plug enters the case.
WIDTH, LENGTH, THICKNESS = 13.0, 19.5, 7.0
OFFSET_MIN, OFFSET_MAX = 3.0, 5.0  # assumed centre-to-front range
BED = 8.6  # fixed distance from device seating plane to bottom of plugged elbow
TEST_THICKNESSES = (6.8, THICKNESS, 7.2)
BED_HALF = WIDTH/2 + 0.75
BED_START = PORT - OFFSET_MAX - 1.0
EXIT_START = PORT - OFFSET_MAX + LENGTH - 2.5
BOLTS = (-11.1, 11.1)
LEDGE, HEAD_SEAT, NUT_SEAT = 5.0, 2.6, 11.8
EAR_BOTTOM = LEDGE - 0.6  # available travel before the feet hit the ledges
WEB_BOTTOM, CAP_RECESS = 1.4, 0.2
CAP_HALF, CAP_LENGTH = 14.6, 14.4
HERE = Path(__file__).resolve().parent


def box(x0, x1, y0, y1, z0, z1):
    return (cq.Workplane("XY").box(x1-x0, y1-y0, z1-z0, centered=False)
            .translate((x0, y0, z0)))


def screen_origin():
    rise = DEPTH * math.sin(math.radians(TILT))
    return (0, -10, REAR_HEIGHT+rise)


def pose(part):
    # Local Y runs from glass to back. Z is height from the lower case edge.
    return part.rotate((0, 0, 0), (1, 0, 0), -TILT).translate(screen_origin())


def cylinder(x, diameter, low, high):
    return (cq.Workplane("XY", origin=(x, PORT, low))
            .circle(diameter/2).extrude(high-low))


def hexagon(x, flats, low, high):
    return (cq.Workplane("XY", origin=(x, PORT, low))
            .polygon(6, flats, circumscribed=True).extrude(high-low))


def outline(gap, low, high):
    return (box(-CAP_HALF-gap, CAP_HALF+gap, PORT-CAP_LENGTH/2-gap,
                PORT+CAP_LENGTH/2+gap, low, high)
            .edges("|Z").fillet(1.6+gap))


def retainer_blank(top):
    relief = box(-7.65, 7.65, -1, 20, -6, -WEB_BOTTOM)
    return outline(0, -EAR_BOTTOM, top).cut(relief)


def travel(thickness):
    # The underside of the web contacts the housing before the feet bottom out.
    return round(BED - WEB_BOTTOM, 6) - thickness


def retainer():
    plate = retainer_blank(-CAP_RECESS)
    window = (box(-6.3, 6.3, PORT-3.4, PORT+3.4, -6, 1)
              .edges("|Z").fillet(1.35))
    plate = plate.cut(window)
    for x in BOLTS:
        plate = plate.cut(cylinder(x, 2.5, -6, 1)).cut(cylinder(x, 4.8, -HEAD_SEAT, 1))
    return plate


def dock():
    base = (box(-30, 30, -31, 31, 0, FOOT).edges("|Z").fillet(9)
            .edges(">Z").fillet(1.35).edges("<Z").chamfer(0.55))
    half = SIZE/2 + SIDE_GAP
    outer = half + 3.1
    seat = (box(-half, half, -FRONT_GAP, DEPTH+7, 0, 40)
            .edges("|Y and <Z").fillet(RADIUS + SIDE_GAP))

    # One continuous saddle with an open arch underneath.
    arch = box(-19, 19, -9, 35, -50, -14).edges("|Y and >Z").fillet(5)
    tray = (box(-outer, outer, -4.6, DEPTH+4, -45, 9)
            .edges("|Z").fillet(3.35).cut(arch)
            .edges(cq.selectors.BoxSelector((-20, -6, -15), (20, 28, -13))).fillet(1.25)
            .cut(box(-32, 32, -9, -FRONT_GAP, LIP_HEIGHT, 20))
            .edges(cq.selectors.NearestToPointSelector((0, -4.6, LIP_HEIGHT))).fillet(0.85)
            .cut(seat).edges(">Z").fillet(1.0))

    # The gap between the back rests provides access for the charging lead.
    post = (box(9.5, 22, DEPTH, DEPTH+5.5, -9, 32)
            .edges("|Y and >Z").fillet(5).edges("not |Y").fillet(1.05))
    tray = tray.union(post).union(post.mirror("YZ"))
    bed = (box(-BED_HALF, BED_HALF, BED_START, 32, -BED, 40)
           .edges("|Z").fillet(0.8))
    # Step down and widen before the earliest possible female connector face.
    exit_slot = (box(-9.5, 9.5, EXIT_START, 34, -11.2, 40)
                 .edges("|Z").fillet(1.5))
    swipe = box(-12, 12, -10, 0, -2.0, 16).edges("|Y and <Z").fillet(4)
    tray = tray.cut(bed).cut(exit_slot).cut(swipe)
    tray = tray.cut(outline(0.4, -LEDGE, 1))
    for x in BOLTS:
        tray = tray.cut(cylinder(x, 2.5, -16, 1))
        tray = tray.cut(hexagon(x, 4.35, -16, -NUT_SEAT))
    lip = cq.selectors.BoxSelector((-12.1, -5, LIP_HEIGHT-0.01),
                                   (12.1, -0.9, LIP_HEIGHT+0.01))
    tray = tray.edges(lip).fillet(0.8)
    body = pose(tray).intersect(box(-40, 40, -40, 40, FOOT-1, 80))
    return base.union(body)


def check_fit(part, plate):
    def clear(a, b):
        assert a.intersect(b).val().Volume() < 1e-6

    # Check insertion at the deepest position and access from above and below.
    max_travel = travel(min(TEST_THICKNESSES))
    clear(part, pose(retainer_blank(40).translate((0, 0, -max_travel))))
    assert HEAD_SEAT + 12 > NUT_SEAT + 1.6
    assert HEAD_SEAT > 2 + CAP_RECESS
    for x in BOLTS:
        screw = cylinder(x, 2, -HEAD_SEAT-12, -HEAD_SEAT).union(
            cylinder(x, 3.8, -HEAD_SEAT, -HEAD_SEAT+2))
        clear(plate, screw)
        clear(part, pose(screw.translate((0, 0, -max_travel))))
        # Feed the nut from the front through the arch, then seat it upwards.
        clear(part, pose(box(x-2.4, x+2.4, -14, PORT+2.4, -19, -16)))
        clear(part, pose(hexagon(x, 4, -19, -NUT_SEAT)))
        clear(part, pose(cylinder(x, 4, -HEAD_SEAT-max_travel, 42)))

    case = (box(-SIZE/2, SIZE/2, 0, DEPTH, 0, SIZE)
            .edges("|Y and <Z").fillet(RADIUS))
    clear(plate, case)
    # Unspecified boss: allow an 11 x 5.4 mm footprint around the metal plug.
    boss = box(-5.5, 5.5, PORT-2.7, PORT+2.7, -2.1, 6.9)
    clear(plate, boss)
    clear(part, pose(boss))
    # Cover the full offset range and lateral play allowed by the case guides.
    # Assume the rear socket is centred in the 7 mm housing.
    first = PORT - OFFSET_MAX + LENGTH
    last = PORT - OFFSET_MIN + LENGTH
    axis = BED - min(TEST_THICKNESSES)/2
    envelopes = [
        (WIDTH, PORT - OFFSET_MAX, last, BED),
        (16, first, last + 28, axis + 5),         # external plug
        (4.4, first + 28, last + 28 + 13, axis + 2.2),  # cable
    ]
    # Sweep along the guides until above both back rests.
    clear(part, pose(case))
    for width, start, end, drop in envelopes:
        half = width/2 + SIDE_GAP
        swept = box(-half, half, start, end, -drop, 50)
        assert pose(swept).val().BoundingBox().zmin > 0
        clear(part, pose(swept))
        clear(plate, box(-half, half, start, end, -drop, -WEB_BOTTOM))

    # A 0.05 mm perturbation each way must hit the web or floor. This catches
    # both a floating elbow and a cap that bottoms out without clamping.
    for thickness in TEST_THICKNESSES:
        drop = travel(thickness)
        gap = LEDGE - EAR_BOTTOM - drop
        assert drop >= 0 and gap > 0
        installed = plate.translate((0, 0, -drop))
        clear(part, pose(installed))
        clear(installed, case)
        clear(installed, boss)
        for offset in (OFFSET_MIN, OFFSET_MAX):
            y = PORT - offset
            shell = box(-WIDTH/2, WIDTH/2, y, y+LENGTH, -BED, thickness-BED)
            clear(installed, shell)
            assert installed.intersect(shell.translate((0, 0, 0.05))).val().Volume() > 0
            assert part.intersect(pose(shell.translate((0, 0, -0.05)))).val().Volume() > 0
        print(f"shell {thickness:.1f} mm: travel {drop:.1f}, foot gap {gap:.1f} mm")


def check_visibility(mesh):
    # Bring the printed geometry back to the screen frame. Include lateral play.
    active = 38.99
    half = active/2 + SIDE_GAP
    angle = math.radians(TILT)
    mesh.apply_translation([-v for v in screen_origin()])
    mesh.apply_transform(trimesh.transformations.rotation_matrix(angle, [1, 0, 0]))
    front = mesh.slice_plane([0, 0, 0], [0, -1, 0])
    band = front.slice_plane([half, 0, 0], [-1, 0, 0]).slice_plane([-half, 0, 0], [1, 0, 0])
    _, y, z = band.vertices.T
    assert abs(z.max() - LIP_HEIGHT) < 0.001
    # Horizontal parallel rays are more restrictive than a seated viewer
    # looking down at the display. Project the lip onto the glass plane.
    margin = (SIZE-active)/2 - (z - y*math.tan(angle)).max()
    assert margin > 0, "front lip obscures active pixels at eye level"
    print(f"lip {z.max():.2f} mm, horizontal parallel-ray clearance {margin:.2f} mm")


def export(part, name):
    assert part.val().isValid() and part.solids().size() == 1
    path = HERE / name
    part.val().exportStl(str(path), tolerance=0.015, angularTolerance=0.10, relative=False)
    mesh = trimesh.load_mesh(path)
    assert mesh.is_volume and mesh.body_count == 1 and mesh.area_faces.min() > 0
    assert abs(mesh.bounds[0, 2]) < 1e-5
    assert abs(mesh.volume / part.val().Volume() - 1) < 0.001
    print(path.name, mesh.extents.round(2), round(mesh.volume / 1000, 2), "cm^3")
    return mesh


if __name__ == "__main__":
    model, plate = dock(), retainer()
    check_fit(model, plate)
    check_visibility(export(model, f"S3Voice-Dock-{TILT}deg.stl"))
    # Export the flat outer face down. In use the counterbores face the device.
    face_down = plate.rotate((0, 0, 0), (1, 0, 0), 180).translate((0, PORT, -CAP_RECESS))
    export(face_down, "S3Voice-Retainer-M2.stl")
