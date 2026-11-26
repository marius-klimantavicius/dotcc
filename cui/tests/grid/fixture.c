/* One input replay against native C and the delivered translated library.
 * Inspect actual nodes/hits and software pixels; never mirror grid state. */
#include "cui_internal.h"
#include <cui/cui_render.h>
#include <stdio.h>
#include <stdlib.h>

#ifdef GRID_NATIVE
int cui_host_is_windows(void) { return 0; }
#endif

static cui_ctx *ui;
static cui_sw_renderer *sw;
static cui_id gid, sid;
static int width = 360, height = 240, rows = 12, checks, failed;
static bool fixed_last;
static unsigned char *pixels;
#define CHECK(x) do { checks++; if (!(x)) { failed++; printf("FAIL %d: %s\n", __LINE__, #x); } } while (0)
#define NEAR(a,b) (fabsf((a)-(b)) < 0.6f)

static cui_node *node(cui_id id) {
    for (int i = 0; i < ui->node_count; i++) if (ui->nodes[i].id == id) return &ui->nodes[i];
    return NULL;
}
static cui_id handle_id(int col) { return cui__hash(&col, sizeof col, gid ^ 0x7E5u); }
static cui_id header_id(int col) { return cui__hash(&col, sizeof col, gid ^ 0x4E1u); }
static cui_scroll_state *scroll(void) { return cui_state(ui, sid, sizeof(cui_scroll_state)); }
static cui_node *marker(int col) {
    cui_node *h = node(handle_id(col));
    return h && h->abs_first >= 0 ? &ui->nodes[h->abs_first] : NULL;
}
static void frame(void) {
    cui_set_viewport(ui, width, height, 1);
    cui_begin_frame(ui, 1.0f / 60);
    gid = cui_make_id(ui, "grid"); sid = gid ^ 0x5C011u;
    cui_grid_column cols[] = {
        { .title="Alpha", .width=160, .sortable=true },
        { .title="Beta", .width=180, .sortable=true },
        { .title="Gamma", .width=200, .fixed=fixed_last }
    };
    cui_grid_opts opts = { .width=CUI_FILL, .height=CUI_FILL, .striped=true };
    int first, last;
    cui_data_grid_begin_ex(ui, "grid", cols, 3, rows, &first, &last, &opts);
    for (int row = first; row < last; row++) {
        cui_data_grid_row(ui, row);
        cui_data_grid_cell_text(ui, "first cell");
        cui_data_grid_cell_text(ui, "second cell");
        cui_data_grid_cell_text(ui, "third cell");
    }
    cui_data_grid_end(ui);
    cui_end_frame(ui);
}
static void settle(void) { for (int i=0; i<8; i++) frame(); }
static void move(float x, float y) { cui_input_mouse_move(ui, x, y); frame(); }
static void down(void) { cui_input_mouse_button(ui, CUI_MOUSE_LEFT, true); frame(); }
static void up(void) { cui_input_mouse_button(ui, CUI_MOUSE_LEFT, false); frame(); }
static void snapshot(const char *name) {
    cui_sw_render(sw, cui_get_draw_data(ui), pixels, width, height, width*4, CUI_SW_RGBA);
    for (int col=0; col<3; col++) {
        cui_node *m=marker(col);
        if (!m || m->rect.x<0 || m->rect.x+2>=width) continue;
        int x=(int)m->rect.x+1, y=(int)node(sid)->rect.y+20;
        int offset=(y*width+x)*4;
        CHECK(pixels[offset]==m->bg.r && pixels[offset+1]==m->bg.g && pixels[offset+2]==m->bg.b);
    }
    char file[80]; snprintf(file, sizeof file, "%s.rgba", name);
    FILE *f = fopen(file, "wb");
    CHECK(f != NULL);
    if (f) { CHECK(fwrite(pixels, 1, width*height*4, f) == (size_t)(width*height*4)); fclose(f); }
    printf("%s view=%.1f,%.1f content=%.1f,%.1f offset=%.1f,%.1f first=%.1f\n", name,
           scroll()->view_w, scroll()->view_h, scroll()->content_w, scroll()->content_h,
           scroll()->x, scroll()->y, node(header_id(0))->rect.x);
}
static void marker_check(int col) {
    cui_node *m = marker(col), *h = node(handle_id(col)), *cell = node(header_id(col));
    CHECK(m != NULL && h != NULL && cell != NULL);
    if (!m || !h || !cell) return;
    CHECK(m->bg.a > 0);
    CHECK(NEAR(m->rect.x + m->rect.w, cell->rect.x + cell->rect.w - 1));
    CHECK(m->rect.x >= h->rect.x && m->rect.x + m->rect.w <= h->rect.x + h->rect.w);
}
static uint32_t color(cui_color c) { return (uint32_t)c.r | ((uint32_t)c.g<<8) | ((uint32_t)c.b<<16) | ((uint32_t)c.a<<24); }

int main(void) {
    sw = cui_sw_create(); cui_sw_set_threads(sw, 1);
    ui = cui_create(&(cui_ctx_desc){ .renderer=cui_sw_iface(sw) });
    CHECK(ui != NULL); if (!ui) return 1;
    pixels = malloc(1200*600*4);
    cui_set_reduced_motion(ui, true);
    settle();
    cui_node *bar = node(sid ^ 0x485342u);
    CHECK(bar && NEAR(bar->rect.h, 14));
    CHECK(NEAR(scroll()->view_h + bar->rect.h, node(gid)->rect.h));
    CHECK(scroll()->content_w > scroll()->view_w);
    marker_check(0); marker_check(1); marker_check(2);
    snapshot("rest");
    cui_node *m = marker(0);
    float mx = m->rect.x + 1, my = node(sid)->rect.y + 15;
    uint32_t resting = color(m->bg);
    move(mx, my);
    CHECK(ui->hot == handle_id(0));
    CHECK(color(marker(0)->bg) != resting);
    snapshot("hover");
    float old_w = node(header_id(0))->rect.w;
    mx = node(header_id(0))->rect.x + old_w;
    move(mx, my);
    CHECK(ui->hot == handle_id(0));
    down();
    CHECK(ui->active == handle_id(0));
    CHECK(color(marker(0)->bg) != resting);
    snapshot("pressed");
    move(mx+65, my+60); /* captured after leaving the header */
    CHECK(NEAR(node(header_id(0))->rect.w, old_w+65));
    snapshot("resized"); up();
    bar = node(sid ^ 0x485342u);
    float bx = bar->rect.x, by = bar->rect.y+7, bw = bar->rect.w;
    float first_x = node(header_id(0))->rect.x;
    move(bx+bw-8, by); down();
    CHECK(scroll()->x > 150);
    CHECK(node(header_id(0))->rect.x < first_x-150);
    snapshot("track-right");
    move(bx+bw+120, by-60);
    CHECK(NEAR(scroll()->x, scroll()->content_w-scroll()->view_w));
    snapshot("drag-right-clamp"); up();
    marker_check(2);
    m = marker(2); mx=m->rect.x+1; my=node(sid)->rect.y+15;
    old_w = node(header_id(2))->rect.w;
    move(mx,my); CHECK(ui->hot == handle_id(2)); down(); move(mx+25,my);
    CHECK(NEAR(node(header_id(2))->rect.w, old_w+25)); up();
    /* A thumb press must keep its grab offset rather than recentering. */
    bar=node(sid ^ 0x485342u);
    float track=bar->rect.w-6;
    float tw=CUI_MAX(28, track*scroll()->view_w/scroll()->content_w);
    float tx=bar->rect.x+3+scroll()->x/(scroll()->content_w-scroll()->view_w)*(track-tw);
    float old_x=scroll()->x;
    move(tx+tw*0.25f,by); down(); CHECK(NEAR(scroll()->x,old_x));
    move(tx+tw*0.25f-45,by);
    CHECK(scroll()->x < old_x-45);
    snapshot("thumb-left"); up();
    move(bx+5,by); down(); CHECK(NEAR(scroll()->x,0)); up();
    /* Existing horizontal, shift-wheel and vertical-wheel paths. */
    move(100,100); cui_input_scroll(ui,-2,0); frame(); settle();
    CHECK(scroll()->x > 0); snapshot("wheel-x");
    float wheel_x=scroll()->x;
    cui_input_key(ui,CUI_KEY_NONE,true,CUI_MOD_SHIFT);
    cui_input_scroll(ui,0,-1); frame(); settle();
    CHECK(scroll()->x > wheel_x);
    cui_input_key(ui,CUI_KEY_NONE,false,0); frame();
    cui_input_scroll(ui,0,-30); frame(); settle();
    CHECK(NEAR(scroll()->y, scroll()->content_h-scroll()->view_h));
    bar=node(sid ^ 0x485342u);
    cui_rect sr=node(sid)->rect;
    CHECK(NEAR(sr.y+sr.h,bar->rect.y));
    /* Last row's bottom is above the separately reserved track. */
    int row=rows-1; cui_id row_id=cui__hash(&row,sizeof row,gid ^ 0x20Bu);
    cui_node *last=node(row_id);
    CHECK(last && NEAR(last->rect.y+last->rect.h,bar->rect.y));
    snapshot("last-row");
    move(sr.x+sr.w-5,sr.y+sr.h-10); down();
    move(sr.x+sr.w-5,sr.y+60);
    CHECK(scroll()->y < scroll()->content_h-scroll()->view_h-50);
    up(); snapshot("vertical-drag");
    /* A wider viewport removes overflow and both actual and target offsets. */
    width=1000; settle();
    CHECK(NEAR(scroll()->x,0) && NEAR(scroll()->tx,0));
    CHECK(NEAR(node(sid ^ 0x485342u)->rect.h,0));
    marker_check(2);
    CHECK(node(header_id(2))->rect.w > 225);
    snapshot("fill-last");
    /* The visible marker at the filled edge is the actual resize target. */
    m=marker(2); mx=m->rect.x+1; my=node(sid)->rect.y+15; old_w=node(header_id(2))->rect.w;
    move(mx,my); CHECK(ui->hot==handle_id(2)); down(); move(mx+50,my);
    CHECK(NEAR(node(header_id(2))->rect.w,old_w+50));
    up(); settle(); CHECK(scroll()->content_w>scroll()->view_w);
    snapshot("fill-resized-overflow");
    /* Resize viewport while captured, then remove overflow during capture. */
    bar=node(sid ^ 0x485342u); move(bar->rect.x+bar->rect.w-8,bar->rect.y+7); down();
    width=1100; settle();
    CHECK(NEAR(scroll()->x,0) && NEAR(scroll()->tx,0));
    move(20,100); CHECK(NEAR(scroll()->x,0)); up();
    width=300; height=160; settle();
    CHECK(NEAR(scroll()->view_h+14,node(gid)->rect.h));
    CHECK(scroll()->x>=0 && scroll()->x<=scroll()->content_w-scroll()->view_w);
    /* A fully clipped right marker must not register a hit outside the grid. */
    m=marker(2); move(m->rect.x+1,node(sid)->rect.y+15); CHECK(ui->hot!=handle_id(2));
    snapshot("narrow-clipped");
    fixed_last=true; settle(); CHECK(node(handle_id(2))==NULL);
    rows=0; settle();
    CHECK(NEAR(scroll()->y,0) && NEAR(scroll()->ty,0));
    snapshot("empty");
    free(pixels); cui_destroy(ui); cui_sw_destroy(sw);
    printf("%d checks, %d failed\n",checks,failed);
    return failed != 0;
}
