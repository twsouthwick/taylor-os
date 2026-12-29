"""Generate the NOAA provider resource from the NWS Public Forecast Zones ZIP.

Usage (with pyshp, shapely and pyproj installed):
    python scripts/generate-nws-snow-coverage.py z_16ap26.zip > coverage.json
"""

import json
import sys

import shapefile
from pyproj import Transformer
from shapely import get_parts, make_valid, normalize, prepare, transform, union_all
from shapely.geometry import Polygon, shape


def polygons(geometry):
    if geometry.geom_type == "Polygon":
        yield geometry
    elif geometry.geom_type in ("MultiPolygon", "GeometryCollection"):
        for part in get_parts(geometry):
            yield from polygons(part)


def encode(ring):
    return [[round(x, 6), round(y, 6)] for x, y in ring.coords[:-1]]


reader = shapefile.Reader(sys.argv[1])
to_wgs84 = Transformer.from_crs(4269, 4326, always_xy=True).transform
zones = [
    polygon
    for row in reader.iterShapeRecords(fields=["STATE"])
    if row.record.STATE not in {"AS", "FM", "GU", "MH", "MP", "PR", "PW", "VI"}
    for polygon in polygons(make_valid(transform(shape(row.shape.__geo_interface__), to_wgs84, interleaved=False)))
]
coverage = union_all(zones)
# Simplify before buffering to avoid offsetting every coastline vertex.
simplified = coverage.simplify(0.005).buffer(-0.02, quad_segs=2).simplify(0.005)
prepare(coverage)
encoded = []
for polygon in polygons(normalize(simplified)):
    outline = [encode(polygon.exterior), *(encode(ring) for ring in polygon.interiors)]
    rounded = Polygon(outline[0], outline[1:])
    if not rounded.is_valid or not coverage.covers(rounded):
        raise ValueError("Simplified coverage must be valid and inside the published coverage")
    encoded.append(outline)
json.dump(encoded, sys.stdout, separators=(",", ":"))
print()
