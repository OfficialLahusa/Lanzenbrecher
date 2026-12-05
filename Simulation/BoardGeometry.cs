using Common;
using System.Numerics;
using Tile = Common.Tile;

namespace Simulation
{
    /// <summary>
    /// Where the board's pieces lie in map coordinates, as the C# client's BoardRenderer places them (tiles 120 wide on the
    /// side, borders and roads 20 wide): tile centers, intersections, the six points of a road, the corners a port's bridges
    /// start from. The same float arithmetic in the same order, so the web client's view matches the client's to the bit.
    /// </summary>
    public sealed class BoardGeometry(Board board, float sideLength = 120, float borderWidth = 20)
    {
        public float SideLength { get; } = sideLength;
        public float BorderWidth { get; } = borderWidth;

        // The inner circle's radius
        public float FlatSideLength { get; } = MathF.Sqrt(3.0f) / 2.0f * sideLength;

        public static Vector2 Direction(float degrees) => new(MathF.Cos(degrees / 180.0f * MathF.PI), MathF.Sin(degrees / 180.0f * MathF.PI));

        public Vector2 TileCenter(int x, int y) => new(x * 2 * FlatSideLength + ((y % 2 == 0) ? FlatSideLength : 0), y * 1.5f * SideLength);

        public Vector2 TileCenter(Tile tile) => TileCenter(tile.X, tile.Y);

        /// <summary>
        /// An intersection lies on the corner of its first neighboring tile (in the order of the corners)
        /// </summary>
        public Vector2 IntersectionCenter(Intersection intersection)
        {
            foreach (Common.Direction.Corner corner in Enum.GetValues<Common.Direction.Corner>())
            {
                if (board.Adjacency.GetTile(intersection, corner) is Tile tile)
                    return TileCenter(tile) + SideLength * Direction(corner.ToAngle());
            }
            throw new InvalidOperationException("Intersection was not properly initialized and lacks adjacent tiles");
        }

        /// <summary>
        /// The tile an edge is drawn from (the east one, else the west one) and the edge's direction from it
        /// </summary>
        public (Tile anchor, Common.Direction.Tile direction) EdgeAnchor(Edge edge)
        {
            if (board.Adjacency.GetEastTile(edge) is Tile east) return (east, edge.Direction.ToWestTileDir());
            if (board.Adjacency.GetWestTile(edge) is Tile west) return (west, edge.Direction.ToEastTileDir());
            throw new InvalidOperationException("Edge doesn't have adjacent tiles");
        }

        /// <summary>
        /// A road's six points (BoardRenderer.AppendRoad): the edge's ends, each moved half a border inward and outward along
        /// the neighboring edges, so roads meet in points
        /// </summary>
        public (Vector2 left, Vector2 right, Vector2 leftInset, Vector2 rightInset, Vector2 leftOutset, Vector2 rightOutset) RoadPoints(Edge edge)
        {
            (Tile anchor, Common.Direction.Tile direction) = EdgeAnchor(edge);
            (Common.Direction.Corner leftCorner, Common.Direction.Corner rightCorner) = direction.GetAdjacentCorners();
            Vector2 center = TileCenter(anchor);
            Vector2 left = center + SideLength * Direction(leftCorner.ToAngle());
            Vector2 right = center + SideLength * Direction(rightCorner.ToAngle());
            float half = BorderWidth / 2;
            return (left, right,
                left + Direction(leftCorner.Mirror().ToAngle()) * half,
                right + Direction(rightCorner.Mirror().ToAngle()) * half,
                left + Direction(leftCorner.Rotate(1).ToAngle()) * half,
                right + Direction(rightCorner.Rotate(-1).ToAngle()) * half);
        }

        /// <summary>
        /// The angles of the two corners a port's bridges start from, seen from the port's tile
        /// </summary>
        public static (float left, float right) PortAngles(Port port)
        {
            (Common.Direction.Corner left, Common.Direction.Corner right) = port.AnchorDirection.GetAdjacentCorners();
            return (left.ToAngle(), right.ToAngle());
        }
    }
}
