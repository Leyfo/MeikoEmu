namespace MeikoEmu
{
    /// <summary>
    /// Representa o estado de um controle de SNES. O layout de bits do
    /// registrador de leitura automática (0x4218/0x4219) é:
    /// B,Y,Select,Start,Up,Down,Left,Right,A,X,L,R,0,0,0,0
    /// </summary>
    public class Joypad
    {
        public bool B, Y, Select, Start, Up, Down, Left, Right, A, X, L, R;

        public ushort ToRegisterValue()
        {
            ushort v = 0;
            if (B) v |= 1 << 15;
            if (Y) v |= 1 << 14;
            if (Select) v |= 1 << 13;
            if (Start) v |= 1 << 12;
            if (Up) v |= 1 << 11;
            if (Down) v |= 1 << 10;
            if (Left) v |= 1 << 9;
            if (Right) v |= 1 << 8;
            if (A) v |= 1 << 7;
            if (X) v |= 1 << 6;
            if (L) v |= 1 << 5;
            if (R) v |= 1 << 4;
            return v;
        }
    }
}
