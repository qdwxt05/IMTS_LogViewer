using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Imts;

namespace Imts.Desktop;

// High-speed, DPI-aware antialiased raster surface for dense waveform curves.
// Keeps axes, text, legends and rulers crisp vector drawings while decoupling
// pan/zoom frame time from WPF StreamGeometry path-widening blowup.
internal sealed class WaveformSurface {
    WriteableBitmap? bitmap;
    uint[] pixels=[];
    int width,height;
    double dpiX=96,dpiY=96;

    const uint BgColor=0xFFFCFEFD;
    const uint GridColor=0xFFE4EFEA;

    public WriteableBitmap? PrepareExisting()=>bitmap;

    public WriteableBitmap Prepare(int pixelWidth,int pixelHeight,double scaleX,double scaleY){
        int w=Math.Max(1,pixelWidth),h=Math.Max(1,pixelHeight);
        double dx=96*scaleX,dy=96*scaleY;
        if(bitmap is null||width!=w||height!=h||Math.Abs(dpiX-dx)>.1||Math.Abs(dpiY-dy)>.1){
            width=w;height=h;dpiX=dx;dpiY=dy;
            pixels=new uint[w*h];
            bitmap=new WriteableBitmap(w,h,dx,dy,PixelFormats.Pbgra32,null);
        }
        Array.Fill(pixels,BgColor);
        return bitmap;
    }

    public void DrawDashedGrid(int verticalTicks,double scaleX,double scaleY){
        int dash=Math.Max(2,(int)Math.Round(3*scaleX));
        int gap=Math.Max(2,(int)Math.Round(3*scaleX));
        int step=dash+gap;
        for(int k=1;k<=2;k++){
            int y=Math.Clamp((int)Math.Round(height*k/3.0),0,height-1);
            int row=y*width;
            for(int x=0;x<width;x++)if((x%step)<dash)pixels[row+x]=GridColor;
        }
        int vDash=Math.Max(2,(int)Math.Round(3*scaleY));
        int vGap=Math.Max(2,(int)Math.Round(3*scaleY));
        int vStep=vDash+vGap;
        for(int k=1;k<verticalTicks;k++){
            int x=Math.Clamp((int)Math.Round(width*(double)k/verticalTicks),0,width-1);
            for(int y=0;y<height;y++)if((y%vStep)<vDash)pixels[y*width+x]=GridColor;
        }
    }

    public void DrawSeries(
        List<(DataBlock Block,int First,int Last)> slice,
        string key,
        double lo,
        double span,
        double low,
        double high,
        Color color,
        double scaleX,
        double scaleY)
    {
        if(slice.Count==0||width<=0||height<=0||span<=0||high<=low)return;
        double invSpan=1.0/span;
        double xScale=(width-1)*invSpan;
        double yScale=(height-1)/(high-low);
        double halfW=Math.Max(0.72,0.78*Math.Min(scaleX,scaleY));
        byte cr=color.R,cg=color.G,cb=color.B;
        uint solid=0xFF000000u|((uint)cr<<16)|((uint)cg<<8)|cb;
        double samplesPerPx=span/Math.Max(1,width);

        double ToX(long sample)=>(sample-lo)*xScale;
        double ToY(double v)=>(height-1)-(v-low)*yScale;

        // Three seamless quality/speed tiers:
        //   <= 1.5 samples/px : exact AA polyline through every visible sample
        //   <= 12  samples/px : exact AA polyline through per-pixel extrema (smooth steep slopes, preserves every spike)
        //   >  12  samples/px : per-pixel [min, max] envelope with balanced horizontal+vertical AA weight
        bool exactAll=samplesPerPx<=1.5;
        bool midPoly=!exactAll&&samplesPerPx<=8.0;

        bool hasPrev=false;
        long prevSample=0;
        string prevGroup="";
        double prevX=0,prevY=0;
        int prevPx=-10;

        for(int si=0;si<slice.Count;si++){
            var (b,rangeFirst,rangeLast)=slice[si];
            if(!b.Values.TryGetValue(key,out var a)){hasPrev=false;continue;}
            if(hasPrev&&(prevSample+1!=b.Start+rangeFirst||prevGroup!=b.Piece.Group))hasPrev=false;
            prevGroup=b.Piece.Group;
            var index=b.Index[key].Value;
            var runs=index.Runs;

            for(int ri=0;ri<runs.Length;ri++){
                var (a0,z0)=runs[ri];
                if(z0<rangeFirst)continue;
                if(a0>rangeLast)break;

                int first=Math.Max(a0,rangeFirst);
                int last=Math.Min(z0,rangeLast);
                if(first>last)continue;
                if(exactAll||midPoly){
                    if(first>a0&&first==rangeFirst)first--;
                    if(last<z0&&last==rangeLast)last++;
                }

                if(hasPrev&&prevSample+1!=b.Start+first)hasPrev=false;

                if(index.IsConstant){
                    double y=ToY(a[first]);
                    double x0=ToX(b.Start+first);
                    double x1=ToX(b.Start+last);
                    if(hasPrev)DrawLineAA(prevX,prevY,x0,y,halfW,cr,cg,cb,solid);
                    if(first==last)DrawDotAA(x0,y,halfW+0.5,cr,cg,cb,solid);
                    else DrawLineAA(x0,y,x1,y,halfW,cr,cg,cb,solid);
                    prevX=x1;prevY=y;prevPx=(int)Math.Round(x1);prevSample=b.Start+last;hasPrev=true;
                    continue;
                }

                if(exactAll){
                    double fx=ToX(b.Start+first),fy=ToY(a[first]);
                    if(hasPrev)DrawLineAA(prevX,prevY,fx,fy,halfW,cr,cg,cb,solid);
                    if(first==last){
                        DrawDotAA(fx,fy,halfW+0.5,cr,cg,cb,solid);
                        prevX=fx;prevY=fy;
                    }else{
                        double lx=fx,ly=fy;
                        for(int i=first+1;i<=last;i++){
                            double nx=ToX(b.Start+i),ny=ToY(a[i]);
                            DrawLineAA(lx,ly,nx,ny,halfW,cr,cg,cb,solid);
                            lx=nx;ly=ny;
                        }
                        prevX=lx;prevY=ly;
                    }
                    prevPx=(int)Math.Round(prevX);
                    prevSample=b.Start+last;
                    hasPrev=true;
                    continue;
                }

                int pxStart=Math.Clamp((int)Math.Floor(ToX(b.Start+first)),0,width-1);
                int pxEnd=Math.Clamp((int)Math.Ceiling(ToX(b.Start+last)),0,width-1);
                double invXScale=1.0/xScale;

                if(midPoly){
                    // Coalesce flat horizontal spans and emit AA segments only where the trace moves vertically.
                    bool inFlat=false;double flatStartX=0,flatY=0;
                    void FlushFlat(){
                        if(!inFlat)return;
                        DrawHLineAA(flatStartX,prevX,flatY,halfW,cr,cg,cb,solid);
                        inFlat=false;
                    }
                    void Emit(int sampleIdx){
                        double nx=ToX(b.Start+sampleIdx),ny=ToY(a[sampleIdx]);
                        if(!hasPrev){
                            if(first==last)DrawDotAA(nx,ny,halfW+0.5,cr,cg,cb,solid);
                            prevX=nx;prevY=ny;prevPx=(int)Math.Round(nx);hasPrev=true;return;
                        }
                        if(Math.Abs(ny-prevY)<0.05){
                            if(!inFlat){inFlat=true;flatStartX=prevX;flatY=prevY;}
                            prevX=nx;prevPx=(int)Math.Round(nx);return;
                        }
                        FlushFlat();
                        DrawLineAA(prevX,prevY,nx,ny,halfW,cr,cg,cb,solid);
                        prevX=nx;prevY=ny;prevPx=(int)Math.Round(nx);
                    }
                    for(int px=pxStart;px<=pxEnd;px++){
                        long g0=(long)Math.Floor(lo+px*invXScale);
                        long g1=(long)Math.Floor(lo+(px+1)*invXScale)-1;
                        if(g1<g0)g1=g0;
                        int s0=(int)Math.Clamp(g0-b.Start,first,last);
                        int s1=(int)Math.Clamp(g1-b.Start,first,last);
                        if(b.Start+s0>g1||b.Start+s1<g0)continue;
                        int minI=s0,maxI=s0;
                        double minV=a[s0],maxV=minV;
                        for(int i=s0+1;i<=s1;i++){
                            double v=a[i];
                            if(v<minV){minV=v;minI=i;}
                            else if(v>maxV){maxV=v;maxI=i;}
                        }
                        if(minV==maxV){Emit(s1);continue;}
                        int earlier=Math.Min(minI,maxI),later=Math.Max(minI,maxI);
                        Emit(s0);
                        if(earlier>s0)Emit(earlier);
                        if(later>earlier)Emit(later);
                        if(s1>later)Emit(s1);
                    }
                    FlushFlat();
                    prevSample=b.Start+last;
                    continue;
                }

                // High-density envelope mode (>12 samples per physical pixel)
                for(int px=pxStart;px<=pxEnd;px++){
                    long g0=(long)Math.Floor(lo+px*invXScale);
                    long g1=(long)Math.Floor(lo+(px+1)*invXScale)-1;
                    if(g1<g0)g1=g0;
                    int s0=(int)Math.Clamp(g0-b.Start,first,last);
                    int s1=(int)Math.Clamp(g1-b.Start,first,last);
                    if(b.Start+s0>g1||b.Start+s1<g0)continue;

                    double minV,maxV;
                    int count=s1-s0+1;
                    if(count<=48){
                        minV=maxV=a[s0];
                        for(int i=s0+1;i<=s1;i++){
                            double v=a[i];
                            if(v<minV)minV=v;
                            else if(v>maxV)maxV=v;
                        }
                    }else{
                        var (minI,maxI)=index.Range(s0,s1);
                        if(minI<0)continue;
                        minV=a[minI];maxV=a[maxI];
                    }

                    double yTop=ToY(maxV);
                    double yBot=ToY(minV);
                    double yFirst=ToY(a[s0]);
                    double yLast=ToY(a[s1]);

                    if(hasPrev){
                        if(px==prevPx+1){
                            double mid=0.5*(prevY+yFirst);
                            if(Math.Abs(prevY-mid)>0.5)DrawVSpanAA(prevPx,Math.Min(prevY,mid),Math.Max(prevY,mid),halfW,cr,cg,cb,solid);
                            if(mid<yTop)yTop=mid;
                            if(mid>yBot)yBot=mid;
                        }else if(px>prevPx+1){
                            DrawLineAA(prevX,prevY,px,yFirst,halfW,cr,cg,cb,solid);
                        }else if(px==prevPx){
                            if(prevY<yTop)yTop=prevY;
                            if(prevY>yBot)yBot=prevY;
                        }
                    }

                    DrawVSpanAA(px,yTop,yBot,halfW,cr,cg,cb,solid);
                    prevX=px;prevPx=px;prevY=yLast;hasPrev=true;
                }
                prevSample=b.Start+last;
            }
        }
    }

    public void Commit(){
        bitmap?.WritePixels(new Int32Rect(0,0,width,height),pixels,width*4,0);
    }

    void Blend(int x,int y,int alpha,byte r,byte g,byte b,uint solid){
        if((uint)x>=(uint)width||(uint)y>=(uint)height||alpha<=0)return;
        int idx=y*width+x;
        if(alpha>=255){pixels[idx]=solid;return;}
        uint dst=pixels[idx];
        int dr=(int)((dst>>16)&0xFF);
        int dg=(int)((dst>>8)&0xFF);
        int db=(int)(dst&0xFF);
        int nr=dr+(((r-dr)*alpha+128)>>8);
        int ng=dg+(((g-dg)*alpha+128)>>8);
        int nb=db+(((b-db)*alpha+128)>>8);
        pixels[idx]=0xFF000000u|((uint)nr<<16)|((uint)ng<<8)|(uint)nb;
    }

    void DrawVSpanAA(int x,double y0,double y1,double halfW,byte r,byte g,byte b,uint solid){
        if((uint)x>=(uint)width)return;
        double topF=y0-halfW,botF=y1+halfW;
        if(botF<0||topF>height-1)return;
        int iy0=Math.Max(0,(int)Math.Floor(topF));
        int iy1=Math.Min(height-1,(int)Math.Floor(botF));
        if(iy0==iy1){
            double cov=Math.Clamp(botF-topF,0,1);
            Blend(x,iy0,(int)(cov*255+0.5),r,g,b,solid);
            return;
        }
        double topCov=Math.Clamp((iy0+1)-topF,0,1);
        Blend(x,iy0,(int)(topCov*255+0.5),r,g,b,solid);
        for(int iy=iy0+1;iy<iy1;iy++)pixels[iy*width+x]=solid;
        double botCov=Math.Clamp(botF-iy1,0,1);
        Blend(x,iy1,(int)(botCov*255+0.5),r,g,b,solid);
    }

    void DrawDotAA(double cx,double cy,double radius,byte r,byte g,byte b,uint solid){
        int x0=Math.Max(0,(int)Math.Floor(cx-radius-1));
        int x1=Math.Min(width-1,(int)Math.Ceiling(cx+radius+1));
        int y0=Math.Max(0,(int)Math.Floor(cy-radius-1));
        int y1=Math.Min(height-1,(int)Math.Ceiling(cy+radius+1));
        for(int y=y0;y<=y1;y++){
            double dy=y-cy;
            for(int x=x0;x<=x1;x++){
                double dx=x-cx;
                double d=Math.Sqrt(dx*dx+dy*dy);
                double cov=Math.Clamp(radius+0.5-d,0,1);
                if(cov>0)Blend(x,y,(int)(cov*255+0.5),r,g,b,solid);
            }
        }
    }

    void DrawHLineAA(double x0,double x1,double y,double halfW,byte r,byte g,byte b,uint solid){
        if(x0>x1)(x0,x1)=(x1,x0);
        int ix0=Math.Max(0,(int)Math.Floor(x0));
        int ix1=Math.Min(width-1,(int)Math.Ceiling(x1));
        if(ix0>ix1)return;
        double topF=y-halfW,botF=y+halfW;
        if(botF<0||topF>height-1)return;
        int iy0=Math.Max(0,(int)Math.Floor(topF));
        int iy1=Math.Min(height-1,(int)Math.Floor(botF));
        for(int iy=iy0;iy<=iy1;iy++){
            double cov=iy0==iy1?Math.Clamp(botF-topF,0,1):iy==iy0?Math.Clamp((iy0+1)-topF,0,1):iy==iy1?Math.Clamp(botF-iy1,0,1):1.0;
            int alpha=(int)(cov*255+0.5);
            if(alpha<=0)continue;
            int row=iy*width;
            if(alpha>=255){
                for(int ix=ix0;ix<=ix1;ix++)pixels[row+ix]=solid;
            }else{
                for(int ix=ix0;ix<=ix1;ix++){
                    uint dst=pixels[row+ix];
                    int dr=(int)((dst>>16)&0xFF),dg=(int)((dst>>8)&0xFF),db=(int)(dst&0xFF);
                    pixels[row+ix]=0xFF000000u|((uint)(dr+(((r-dr)*alpha+128)>>8))<<16)|((uint)(dg+(((g-dg)*alpha+128)>>8))<<8)|(uint)(db+(((b-db)*alpha+128)>>8));
                }
            }
        }
    }

    void DrawLineAA(double x0,double y0,double x1,double y1,double halfW,byte r,byte g,byte b,uint solid){
        if(Math.Abs(y1-y0)<0.05){DrawHLineAA(x0,x1,y0,halfW,r,g,b,solid);return;}
        double minX=-2,maxX=width+1,minY=-2,maxY=height+1;
        if(!ClipSegment(ref x0,ref y0,ref x1,ref y1,minX,maxX,minY,maxY))return;
        double dx=x1-x0,dy=y1-y0;
        double len=Math.Sqrt(dx*dx+dy*dy);
        if(len<1e-4){DrawDotAA(x0,y0,halfW,r,g,b,solid);return;}

        double adx=Math.Abs(dx),ady=Math.Abs(dy);
        if(adx>=ady){
            if(x0>x1){(x0,x1)=(x1,x0);(y0,y1)=(y1,y0);dx=-dx;dy=-dy;}
            double cosT=adx/len;
            double vHalf=(halfW+0.5)/cosT;
            int ix0=Math.Max(0,(int)Math.Floor(x0));
            int ix1=Math.Min(width-1,(int)Math.Ceiling(x1));
            for(int ix=ix0;ix<=ix1;ix++){
                double t=Math.Clamp((ix-x0)/dx,0,1);
                double yCenter=y0+t*dy;
                double endFactor=1.0;
                if(ix<x0)endFactor=Math.Clamp(1-(x0-ix),0,1);
                else if(ix>x1)endFactor=Math.Clamp(1-(ix-x1),0,1);
                int iy0=Math.Max(0,(int)Math.Floor(yCenter-vHalf));
                int iy1=Math.Min(height-1,(int)Math.Ceiling(yCenter+vHalf));
                for(int iy=iy0;iy<=iy1;iy++){
                    double dist=Math.Abs(iy-yCenter)*cosT;
                    double cov=Math.Clamp(halfW+0.5-dist,0,1)*endFactor;
                    if(cov>0)Blend(ix,iy,(int)(cov*255+0.5),r,g,b,solid);
                }
            }
        }else{
            if(y0>y1){(x0,x1)=(x1,x0);(y0,y1)=(y1,y0);dx=-dx;dy=-dy;}
            double sinT=ady/len;
            double hHalf=(halfW+0.5)/sinT;
            int iy0=Math.Max(0,(int)Math.Floor(y0));
            int iy1=Math.Min(height-1,(int)Math.Ceiling(y1));
            for(int iy=iy0;iy<=iy1;iy++){
                double t=Math.Clamp((iy-y0)/dy,0,1);
                double xCenter=x0+t*dx;
                double endFactor=1.0;
                if(iy<y0)endFactor=Math.Clamp(1-(y0-iy),0,1);
                else if(iy>y1)endFactor=Math.Clamp(1-(iy-y1),0,1);
                int ix0=Math.Max(0,(int)Math.Floor(xCenter-hHalf));
                int ix1=Math.Min(width-1,(int)Math.Ceiling(xCenter+hHalf));
                for(int ix=ix0;ix<=ix1;ix++){
                    double dist=Math.Abs(ix-xCenter)*sinT;
                    double cov=Math.Clamp(halfW+0.5-dist,0,1)*endFactor;
                    if(cov>0)Blend(ix,iy,(int)(cov*255+0.5),r,g,b,solid);
                }
            }
        }
    }

    static bool ClipSegment(ref double x0,ref double y0,ref double x1,ref double y1,double minX,double maxX,double minY,double maxY){
        double dx=x1-x0,dy=y1-y0;
        double t0=0,t1=1;
        static bool Clip(double p,double q,ref double t0,ref double t1){
            if(p==0)return q>=0;
            double r=q/p;
            if(p<0){if(r>t1)return false;if(r>t0)t0=r;}
            else{if(r<t0)return false;if(r<t1)t1=r;}
            return true;
        }
        if(!Clip(-dx,x0-minX,ref t0,ref t1))return false;
        if(!Clip(dx,maxX-x0,ref t0,ref t1))return false;
        if(!Clip(-dy,y0-minY,ref t0,ref t1))return false;
        if(!Clip(dy,maxY-y0,ref t0,ref t1))return false;
        double nx0=x0+t0*dx,ny0=y0+t0*dy;
        double nx1=x0+t1*dx,ny1=y0+t1*dy;
        x0=nx0;y0=ny0;x1=nx1;y1=ny1;
        return true;
    }
}
