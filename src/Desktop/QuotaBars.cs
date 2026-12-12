using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace CodexSwitch
{
    // The RichEdit owns all visible text and copying. Each bar follows the corresponding
    // line's actual character position, including wrapped failure messages above it.
    internal sealed class QuotaBars : Control
    {
        internal struct Reading
        {
            internal int Start, End, NumberStart, NumberEnd;
            internal double Remaining;
        }
        private readonly DetailPreview preview;
        private List<Reading> readings=new List<Reading>();

        internal QuotaBars(DetailPreview preview)
        {
            this.preview=preview;
            Name="QuotaBars"; AccessibleRole=AccessibleRole.Graphic;
            AccessibleName="上次剩余比例，数字见同一行的额度摘要";
            Dock=DockStyle.Right; Width=184; BackColor=NativeStyle.Surface;
            TabStop=false; Visible=false; DoubleBuffered=true; ResizeRedraw=true;
            preview.SizeChanged+=delegate { Invalidate(); };
            preview.TextChanged+=delegate { Invalidate(); };
            preview.FormatText=FormatReadings;
        }

        private void FormatReadings()
        {
            preview.SelectAll(); preview.SelectionColor=NativeStyle.Muted;
            foreach(var reading in readings)
            {
                if(reading.NumberEnd>preview.TextLength) break;
                preview.Select(reading.Start,reading.NumberStart-reading.Start);
                preview.SelectionColor=NativeStyle.Ink;
                preview.Select(reading.NumberStart,reading.NumberEnd-reading.NumberStart);
                preview.SelectionColor=SystemInformation.HighContrast?SystemColors.WindowText:NativeStyle.Primary;
            }
        }

        internal void SetReadings(List<Reading> values)
        {
            bool changed=values.Count!=readings.Count;
            for(int i=0;!changed && i<values.Count;i++) changed=!values[i].Equals(readings[i]);
            if(!changed) return;
            readings=values;
            Visible=values.Count>0;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var graphics=e.Graphics;
            graphics.SmoothingMode=SmoothingMode.AntiAlias;
            int length=preview.TextLength;
            using(var track=new SolidBrush(SystemInformation.HighContrast?SystemColors.WindowText:Color.FromArgb(229,234,247)))
            using(var fill=new SolidBrush(NativeStyle.Primary))
            {
                foreach(var reading in readings)
                {
                    if(reading.End>length) break;
                    int center=preview.GetPositionFromCharIndex(reading.NumberStart).Y+preview.Font.Height*3/4;
                    var bounds=new Rectangle(12,center-4,Width-14,8);
                    using(var path=NativeStyle.RoundedRectangle(bounds,4))
                        graphics.FillPath(track,path);
                    int width=(int)Math.Round(reading.Remaining*bounds.Width/100);
                    if(width<=0) continue;
                    bounds.Width=width;
                    if(width<8) graphics.FillRectangle(fill,bounds);
                    else using(var path=NativeStyle.RoundedRectangle(bounds,4)) graphics.FillPath(fill,path);
                }
            }
        }
    }
}
